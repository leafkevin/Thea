using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

namespace Thea.Cache;

public class RedisCache : IDistributedCache
{
    private readonly string appId;
    private Func<string, int> databaseSelector;
    private readonly ConnectionMultiplexer connection;
    //private readonly ConcurrentDictionary<string, ConcurrentQueue<TaskCompletionSource<object>>> valueWaiters = new();

    public RedisCache(IServiceProvider serviceProvider)
    {
        var configuration = serviceProvider.GetService<IConfiguration>();
        this.appId = configuration.GetValue<string>("AppId");
        var endPoints = configuration.GetSection("Redis:EndPoints").Get<string[]>();
        var password = configuration.GetValue<string>("Redis:Password");
        var timeout = configuration.GetValue("Redis:Timeout", 10000);
        var syncTimeout = configuration.GetValue("Redis:SyncTimeout", 10000);
        var workerCount = configuration.GetValue("Redis:WorkerCount", 500);
        var keepAlive = configuration.GetValue("Redis:KeepAlive", 300);
        var databaseIndex = configuration.GetValue("Redis:Database", 0);
        this.databaseSelector = f => 0;

        var ipEndPoints = new EndPointCollection();
        foreach (var endPoint in endPoints)
        {
            var values = endPoint.Split(":").ToList();
            int port = int.Parse(values[1]);
            if (!IPAddress.TryParse(values[0], out var ipAddress))
            {
                var addresses = Dns.GetHostAddresses(values[0]);
                if (addresses != null)
                {
                    foreach (var address in addresses)
                    {
                        ipEndPoints.Add(new IPEndPoint(address, port));
                    }
                }
            }
            else ipEndPoints.Add(new IPEndPoint(ipAddress, int.Parse(values[1])));
        }

        this.connection = ConnectionMultiplexer.Connect(new ConfigurationOptions
        {
            EndPoints = ipEndPoints,
            Password = password,
            ConnectTimeout = timeout,
            SyncTimeout = syncTimeout,
            AbortOnConnectFail = false,
            KeepAlive = keepAlive,
            AllowAdmin = true,
            DefaultDatabase = databaseIndex,
            SocketManager = new SocketManager(this.appId, workerCount, true)
        });
    }
    public void UserDatabase(Func<string, int> databaseSelector)
        => this.databaseSelector = databaseSelector;
    public void Set(string key, object value, int lifetimeMinutes = 120)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);
        if (value == null)
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        TimeSpan? expires = null;
        var jsonValue = value.ToJson();
        if (value == null)
        {
            jsonValue = string.Empty;
            expires = TimeSpan.FromMinutes(1);
        }
        else if (lifetimeMinutes > 1)
        {
            //增加随机秒数，避免缓存雪崩
            var randomSeconds = Random.Shared.Next(-60, 60);
            expires = TimeSpan.FromMinutes(lifetimeMinutes)
                .Add(TimeSpan.FromSeconds(randomSeconds));
        }
        else expires = TimeSpan.FromMinutes(lifetimeMinutes);
        database.StringSet(key, jsonValue, expires);
    }
    public async Task SetAsync(string key, object value, int lifetimeMinutes = 120)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);
        var database = connection.GetDatabase(this.databaseSelector(key));
        TimeSpan? expires = null;
        var jsonValue = value.ToJson();
        if (value == null)
        {
            jsonValue = string.Empty;
            expires = TimeSpan.FromMinutes(1);
        }
        else if (lifetimeMinutes > 1)
        {
            //增加随机秒数，避免缓存雪崩
            var randomSeconds = Random.Shared.Next(-60, 60);
            expires = TimeSpan.FromMinutes(lifetimeMinutes)
                .Add(TimeSpan.FromSeconds(randomSeconds));
        }
        else expires = TimeSpan.FromMinutes(lifetimeMinutes);
        await database.StringSetAsync(key, jsonValue, expires);
    }
    public bool TryGet<T>(string key, out T result)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        var redisValue = database.StringGet(key);
        if (redisValue.IsNullOrEmpty)
        {
            result = default;
            return false;
        }
        result = redisValue.ToString().JsonTo<T>();
        return true;
    }
    public T Get<T>(string key)
    {
        this.TryGet<T>(key, out var result);
        return result;
    }
    public T GetOrCreate<T>(string key, Func<T> cacheGetter, int lifetimeMinutes = 120)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        var redisValue = database.StringGet(key);
        if (redisValue.IsNull)
        {
            var result = cacheGetter.Invoke();
            this.Set(key, result, lifetimeMinutes);
            return result;
        }
        //有值，只不过是空字符串，缓存了null值
        if (redisValue.IsNullOrEmpty)
            return default;
        return redisValue.ToString().JsonTo<T>();
    }
    public async Task<(bool, T)> GetAsync<T>(string key)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        var redisValue = await database.StringGetAsync(key);
        if (redisValue.IsNullOrEmpty)
            return (false, default);
        return (true, redisValue.ToString().JsonTo<T>());
    }
    public async Task<T> GetOrCreateAsync<T>(string key, Func<Task<T>> cacheGetter, int lifetimeMinutes = 120)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        var redisValue = await database.StringGetAsync(key);
        if (redisValue.IsNull)
        {
            //防止单进程缓存穿透
            //var myWaiters = this.valueWaiters.GetOrAdd(key, f => new ConcurrentQueue<TaskCompletionSource<object>>());
            //var myWaiter = new TaskCompletionSource<object>();
            //myWaiters.Enqueue(myWaiter);
            //if (myWaiters.Count > 1)
            //    return (T)await myWaiter.Task;
            var value = await cacheGetter.Invoke();
            //while (myWaiters.TryDequeue(out var waiter))
            //    waiter.TrySetResult(value);
            //if (value == null) return default;
            await this.SetAsync(key, value, lifetimeMinutes);
            return value;
        }
        //有值，只不过是空字符串，缓存了null值
        if (redisValue.IsNullOrEmpty)
            return default;
        return redisValue.ToString().JsonTo<T>();
    }
    public long Increment(string key, long value = 1)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        return database.StringIncrement(key, value);
    }
    public async Task<long> IncrementAsync(string key, long value = 1)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        return await database.StringIncrementAsync(key, value);
    }
    public long Decrement(string key, long value = 1)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        return database.StringDecrement(key, value);
    }
    public async Task<long> DecrementAsync(string key, long value = 1)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        return await database.StringDecrementAsync(key, value);
    }
    public void Remove(string key)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);
        var database = connection.GetDatabase(this.databaseSelector(key));
        database.KeyDelete(key);
    }
    public async Task RemoveAsync(string key)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentNullException(key);

        var database = connection.GetDatabase(this.databaseSelector(key));
        await database.KeyDeleteAsync(key);
    }
}