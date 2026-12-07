using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Thea.Json;
using Thea.Logging;

namespace Thea.MessageDriven;

class RabbitConsumer
{
    // 每个物理队列消费者独占一个 Mailbox，容量不与其他队列或分片共享。
    private Mailbox mailbox;
    private readonly SemaphoreSlim acknowledgementLocker = new(1, 1);
    // 完整启停流程互斥，可以跨 await 持有。
    private readonly SemaphoreSlim lifecycleLocker = new(1, 1);
    // 接纳状态、工作项计数和排空通知的短临界区，不能跨 await 持有。
    private readonly object stateSyncRoot = new();
    private int workers = 0;
    private readonly MessageDrivenService parent;
    private readonly ILogger<RabbitConsumer> logger;
    private readonly Dictionary<string, Func<string, Task<string>>> exchangeHandlers;
    private ConnectionFactory factory;
    private IConnection connection;
    private IChannel channel;
    private AsyncEventingBasicConsumer consumer;
    private string consumerTag;
    //0:未启动, 1:运行中, 2:关闭中
    private int state = 0;
    private TaskCompletionSource<bool> workersWaiter;

    private DispatchInfo dispatchInfo;
    public volatile int PrefetchCount;
    public volatile bool IsLogEnabled;

    private QueueType queueType => this.dispatchInfo.QueueType;
    private bool isMailbox => this.dispatchInfo.Queue.IsMailbox;
    public string QueueId => this.dispatchInfo.Queue.QueueId;
    public int QueueIndex => this.dispatchInfo.QueueIndex;
    public string QueueName => this.dispatchInfo.QueueName;
    public string ConsumerId { get; private set; }
    public Queue Queue { get; set; }
    public bool IsActivated => Volatile.Read(ref this.state) == 1 && (this.connection?.IsOpen ?? false)
        && (this.channel?.IsOpen ?? false) && (this.consumer?.IsRunning ?? false);
    public bool IsBusying => Volatile.Read(ref this.workers) > 0;

    public RabbitConsumer(DispatchInfo dispatchInfo, MessageDrivenService parent, IServiceProvider serviceProvider, int prefetchCount = 250, Dictionary<string, MethodInfo> exchangeMethodInfos = null)
    {
        this.parent = parent;
        this.dispatchInfo = dispatchInfo;
        this.ConsumerId = ObjectId.NewId();
        this.PrefetchCount = prefetchCount;
        this.logger = serviceProvider.GetService<ILogger<RabbitConsumer>>();
        var configuration = serviceProvider.GetService<IConfiguration>();
        var user = configuration.GetValue<string>("MessageDriven:User");
        var password = configuration.GetValue<string>("MessageDriven:Password");
        if (exchangeMethodInfos != null)
        {
            this.exchangeHandlers = new();
            foreach (var exchange in exchangeMethodInfos.Keys)
            {
                var consumerHandler = this.CreateConsumerHandler(serviceProvider, exchangeMethodInfos[exchange]);
                this.exchangeHandlers.TryAdd(exchange, consumerHandler);
            }
        }

        this.factory = new ConnectionFactory
        {
            UserName = user,
            Password = password,
            // Mailbox 模式由框架在旧任务排空后重建连接，避免自动恢复叠加旧投递。
            AutomaticRecoveryEnabled = !this.isMailbox,
            ConsumerDispatchConcurrency = 1,
            RequestedHeartbeat = TimeSpan.FromSeconds(10),
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
            //当队列很多，消息也很多时，quorum queue选举时间会变长，默认：20s
            ContinuationTimeout = TimeSpan.FromSeconds(120),
            ClientProperties = new Dictionary<string, object>()
            {
                { "connection_name", this.QueueName},
                { "client_api", "Thea.MessageDriven" }
            }
        };
    }
    public async Task StartAsync()
    {
        await this.lifecycleLocker.WaitAsync();
        try { await this.StartCoreAsync(); }
        finally { this.lifecycleLocker.Release(); }
    }
    private async Task StartCoreAsync()
    {
        try
        {
            lock (this.stateSyncRoot)
            {
                if (this.state != 0) return;
                if (this.workers != 0)
                    throw new InvalidOperationException($"消费者启动失败，仍有{this.workers}个Worker未结束，ConsumerId: {this.ConsumerId}, QueueName: {this.QueueName}");
                // 状态发布与排空通知初始化不可被消息接纳或旧工作项退出打断。
                this.workersWaiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref this.state, 1);
            }
            // 使用同一启动快照设置本地容量和 Broker QoS，避免配置更新造成两者不一致。
            var prefetchCount = this.PrefetchCount;
            if (prefetchCount is < 1 or > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(this.PrefetchCount), "PrefetchCount 必须在 1 到 65535 之间。");
            if (this.mailbox != null) await this.mailbox.DisposeAsync();
            if (this.isMailbox)
            {
                if (!this.dispatchInfo.Queue.IsSingleActiveConsumer)
                    throw new InvalidOperationException("Mailbox 要求单活消费者。");
                this.mailbox = new Mailbox(prefetchCount,
                    ex => this.logger.LogTagError("RabbitConsumer", ex, $"Mailbox 工作项异常：{this.QueueName}"));
            }
            this.connection = await this.factory.CreateConnectionAsync(this.parent.tcpEndPoints, this.ConsumerId);
            this.channel = await this.connection.CreateChannelAsync();
            await this.channel.BasicQosAsync(0, (ushort)prefetchCount, false);
            switch (this.queueType)
            {
                case QueueType.Heartbeat:
                    await this.channel.QueueDeclareAsync(this.QueueName, true, true, false);
                    await this.channel.QueueBindAsync(this.QueueName, Consts.HeartbeatExchange, this.parent.AppId);
                    await this.BindHeartbeatHandler();
                    break;
                case QueueType.Message: await this.BindUserMessageHandler(); break;
                case QueueType.Transfer: await this.BindTransferHandler(); break;
                case QueueType.RpcResult:
                    await this.channel.QueueDeclareAsync(this.QueueName, false, true, false);
                    await this.channel.QueueBindAsync(this.QueueName, Consts.RpcExchange, this.parent.ServiceId);
                    await this.BindRpcResultHandler();
                    break;
            }
        }
        catch (Exception ex)
        {
            lock (this.stateSyncRoot) Volatile.Write(ref this.state, 0);
            await this.DisposeAsync();
            this.logger.LogTagError("RabbitConsumer", ex, $"启动消费者失败，QueueName: {this.QueueName}, ConsumerId: {this.ConsumerId}, Workers: {Volatile.Read(ref this.workers)}");
            Console.WriteLine($"启动消费者失败，QueueName: {this.QueueName}, ConsumerId: {this.ConsumerId}, Workers: {Volatile.Read(ref this.workers)}");
        }
    }
    public async Task ShutdownAsync()
    {
        await this.lifecycleLocker.WaitAsync();
        try { await this.ShutdownCoreAsync(); }
        finally { this.lifecycleLocker.Release(); }
    }
    private async Task ShutdownCoreAsync()
    {
        Task workersTask = null;
        lock (this.stateSyncRoot)
        {
            if (this.state != 1) return;
            Volatile.Write(ref this.state, 2);
            workersTask = this.workers > 0
                ? this.workersWaiter.Task : Task.CompletedTask;
        }
        try
        {
            using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            //先停止投递
            if (this.channel?.IsOpen == true && !string.IsNullOrEmpty(this.consumerTag))
                await this.channel.BasicCancelAsync(this.consumerTag, cancellationToken: timeoutSource.Token);

            // 等待所有已接纳投递完成业务、回包和确认，而非仅等待接收回调返回。
            await workersTask.WaitAsync(timeoutSource.Token);
            if (this.isMailbox)
                await this.mailbox.DisposeAsync().AsTask().WaitAsync(timeoutSource.Token);
        }
        catch (Exception ex)
        {
            this.logger.LogTagError("RabbitConsumer", ex, $"关闭消费者失败，QueueName: {this.QueueName}, ConsumerId: {this.ConsumerId}, Workers: {Volatile.Read(ref this.workers)}");
            Console.WriteLine($"启动消费者失败，QueueName: {this.QueueName}, ConsumerId: {this.ConsumerId}, Workers: {Volatile.Read(ref this.workers)}");
        }
        finally
        {
            //释放资源
            await this.DisposeAsync();
            lock (this.stateSyncRoot)
                Interlocked.Exchange(ref this.state, 0);
        }
    }
    public async Task<bool> HasMessage()
    {
        if (Volatile.Read(ref this.workers) > 0)
            return true;
        if (await this.MessageCount() > 0)
            return true;
        return false;
    }
    public async Task<uint> MessageCount()
    {
        if (!(this.channel?.IsOpen ?? false)) return 0;
        try
        {
            return await this.channel.MessageCountAsync(this.QueueName);
        }
        catch (AlreadyClosedException)
        {
            return 0;
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
    }
    private async Task DisposeAsync()
    {
        try
        {
            if (this.channel != null)
                await this.channel.DisposeAsync();
        }
        catch (Exception ex)
        {
            this.logger.LogTagError("RabbitConsumer", ex, $"DisposeAsync，关闭Channel失败, ConsumerId: {this.ConsumerId}, QueueName: {this.QueueName}");
        }
        try
        {
            if (this.connection != null)
                await this.connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            this.logger.LogTagError("RabbitConsumer", ex, $"DisposeAsync，关闭Connection失败, ConsumerId: {this.ConsumerId}, QueueName: {this.QueueName}");
        }
        this.channel = null;
        this.connection = null;
        this.consumer = null;
        this.consumerTag = null;
    }
    private async Task SafeNack(IChannel rabbitChannel, ulong deliveryTag, bool requeue = true)
    {
        await this.acknowledgementLocker.WaitAsync();
        try
        {
            if (rabbitChannel?.IsOpen ?? false)
                await rabbitChannel.BasicNackAsync(deliveryTag, false, requeue);
        }
        catch (Exception ex)
        {
            this.logger.LogTagError("RabbitConsumer", ex, $"SafeNack，拒绝消息失败, ConsumerId: {this.ConsumerId}, QueueName: {this.QueueName}, DeliveryTag: {deliveryTag}");
        }
        finally { this.acknowledgementLocker.Release(); }
    }
    private async Task AckAsync(IChannel rabbitChannel, ulong deliveryTag)
    {
        await this.acknowledgementLocker.WaitAsync();
        try { await rabbitChannel.BasicAckAsync(deliveryTag, false); }
        finally { this.acknowledgementLocker.Release(); }
    }
    private static string ReadHeader(IDictionary<string, object> headers, string name)
    {
        if (headers == null || !headers.TryGetValue(name, out var value) || value == null) return null;
        return value switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            ReadOnlyMemory<byte> bytes => Encoding.UTF8.GetString(bytes.Span),
            string text => text,
            _ => throw new FormatException($"消息头{name}必须是字符串。")
        };
    }
    private async Task BindUserMessageHandler()
    {
        this.consumer = new AsyncEventingBasicConsumer(this.channel);
        //用户消息队列
        this.consumer.ReceivedAsync += async (model, ea) =>
        {
            var rabbitChannel = this.channel;
            var deliveryTag = ea.DeliveryTag;
            if (!await this.TryEnterAsync())
            {
                await this.SafeNack(rabbitChannel, deliveryTag);
                return;
            }
            string traceId = null;
            string routingKey = null;
            string jsonBody = null;
            var messageId = ea.BasicProperties.MessageId;
            var messageType = ea.BasicProperties.Type;
            var headers = ea.BasicProperties.Headers;
            var exchange = ea.Exchange;
            var replyTo = ea.BasicProperties.ReplyTo;
            try
            {
                traceId = ReadHeader(headers, "TraceId");
                routingKey = ReadHeader(headers, "RoutingKey");
                if (this.isMailbox && string.IsNullOrEmpty(routingKey))
                    throw new FormatException("Mailbox 消息必须包含原始 RoutingKey 消息头。");
                // 回调返回前复制正文，后台任务不再引用 ea 的内存和属性。
                jsonBody = Encoding.UTF8.GetString(ea.Body.Span);
            }
            catch (Exception ex)
            {
                try
                {
                    this.logger.LogTagError("RabbitConsumer", ex, $"消息协议无效：{this.QueueName}");
                    // 无效协议不立即循环重投；配置 DLX 后进入死信队列。
                    await this.SafeNack(rabbitChannel, deliveryTag, false);
                }
                finally { await this.ExitAsync(); }
                return;
            }
            if (this.isMailbox)
            {
                try { await this.mailbox.EnqueueAsync(routingKey, ExecuteAsync); }
                catch
                {
                    try { await this.SafeNack(rabbitChannel, deliveryTag); }
                    finally { await this.ExitAsync(); }
                    throw;
                }
            }
            else await ExecuteAsync();

            //方法内引用的变量自动封装闭包，不会多消息共享，避免多线程并发问题
            async Task ExecuteAsync()
            {
                IDisposable scopeObj = null;
                try
                {
                    var iLoop = 0;
                    Exception exception = null;
                    bool isSuccess = true;

                    //内部消息，交给消息总分发处处理
                    string result = null;
                    var createdAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    switch (messageType)
                    {
                        case Consts.UserMessage:
                        case Consts.RpcMessage:
                            //赋值TraceId，用于日志跟踪
                            if (!string.IsNullOrEmpty(traceId))
                                scopeObj = this.logger.BeginScope(new LogEntity { TraceId = traceId });

                            while (iLoop < 3)
                            {
                                try
                                {
                                    var typedConsumerHandler = this.exchangeHandlers[exchange];
                                    result = await typedConsumerHandler.Invoke(jsonBody);
                                    isSuccess = true;
                                    break;
                                }
                                catch (Exception ex)
                                {
                                    isSuccess = false;
                                    exception = ex.InnerException ?? ex;
                                }
                                iLoop++;
                            }
                            if (!isSuccess) result = exception.ToString();
                            var logId = ObjectId.NewId();

                            if (this.IsLogEnabled || !isSuccess)
                            {
                                await this.parent.ProcessMessage(new Message
                                {
                                    MessageId = messageId,
                                    Type = Consts.Logs,
                                    TraceId = traceId,
                                    Body = new ExecLog
                                    {
                                        LogId = logId,
                                        TraceId = traceId,
                                        Exchange = exchange,
                                        RoutingKey = routingKey,
                                        Queue = this.QueueName,
                                        Body = jsonBody,
                                        IsSuccess = isSuccess,
                                        Result = result,
                                        RetryTimes = iLoop,
                                        UpdatedBy = this.parent.AppId,
                                        UpdatedAt = DateTime.UtcNow
                                    }
                                });
                            }
                            var hasScope = ScopeLogger.TryGetScope(out var lastScopeState);
                            if (!hasScope || hasScope && lastScopeState.IsEnabled)
                            {
                                var resultBody = isSuccess ? "success" : "failed";
                                var updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                this.logger.LogEntity(new LogEntity
                                {
                                    Id = logId,
                                    ApiType = (int)ApiType.LocalInvoke,
                                    TraceId = traceId,
                                    Tag = "RabbitConsumer",
                                    Body = $"consumed {resultBody}, queue: {this.QueueName}, exchange: {exchange}, routingKey: {routingKey}",
                                    LogLevel = (int)(isSuccess ? LogLevel.Information : LogLevel.Error),
                                    Exception = exception,
                                    Request = jsonBody,
                                    Response = result,
                                    UpdatedAt = updatedAt,
                                    Elapsed = (int)(updatedAt - createdAt)
                                });
                            }
                            if (messageType == Consts.RpcMessage)
                            {
                                //Console.WriteLine($"RpcMessage, Publish Response, MessageId: {message.MessageId}, ReplyTo:{replyToQueue}, DateTime: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
                                var replyToQueue = replyTo;
                                var rpcMessageType = isSuccess ? Consts.RpcResponse : Consts.RpcFailure;
                                await this.parent.ProcessMessage(new Message
                                {
                                    MessageId = messageId,
                                    Type = rpcMessageType,
                                    Exchange = Consts.RpcExchange,
                                    RoutingKey = replyToQueue,
                                    ReplyTo = replyTo,
                                    Body = result,
                                    TraceId = traceId,
                                    Waiter = new(TaskCreationOptions.RunContinuationsAsynchronously)
                                });
                            }
                            //RPC消息直接跳过，因为异常已经返回到前端了
                            if (!isSuccess && messageType == Consts.UserMessage)
                                throw exception;
                            break;
                    }
                    await this.AckAsync(rabbitChannel, deliveryTag);
                }
                catch (Exception ex)
                {
                    var messageJson = new Message
                    {
                        MessageId = messageId,
                        Type = messageType,
                        TraceId = traceId,
                        Exchange = exchange,
                        RoutingKey = routingKey,
                        ReplyTo = replyTo,
                        Body = jsonBody
                    }.ToJson();
                    this.logger.LogTagError("RabbitConsumer", ex, $"BindUserMessageHandler，处理用户消息异常, ConsumerId: {this.ConsumerId}, Message: {messageJson}");
                    Console.WriteLine($"处理用户消息异常, Message: {messageJson}, Exception: {ex}");
                    await this.SafeNack(rabbitChannel, deliveryTag);
                }
                finally
                {
                    try { scopeObj?.Dispose(); }
                    finally { await this.ExitAsync(); }
                }
            }
        };
        this.consumerTag = await this.channel.BasicConsumeAsync(this.QueueName, false, this.consumer);
    }
    private async Task BindHeartbeatHandler()
    {
        this.consumer = new AsyncEventingBasicConsumer(this.channel);
        this.consumer.ReceivedAsync += async (model, ea) =>
        {
            if (!await this.TryEnterAsync())
                return;

            try
            {
                var body = Encoding.UTF8.GetString(ea.Body.Span);
                if (ea.BasicProperties.AppId == this.parent.AppId)
                {
                    await this.parent.ProcessMessage(new Message
                    {
                        MessageId = ea.BasicProperties.MessageId,
                        //Heartbeat消息类型
                        Type = ea.BasicProperties.Type,
                        //服务ID
                        Body = body
                    });
                }
                await this.channel.BasicAckAsync(ea.DeliveryTag, false);
            }
            catch (Exception ex)
            {
                this.logger.LogTagError("RabbitConsumer", ex, $"BindHeartbeatHandler，处理心跳消息失败, ConsumerId: {this.ConsumerId}");
                await this.SafeNack(this.channel, ea.DeliveryTag);
            }
            finally
            {
                await this.ExitAsync();
            }
        };
        this.consumerTag = await this.channel.BasicConsumeAsync(this.QueueName, false, this.consumer);
    }
    private async Task BindRpcResultHandler()
    {
        this.consumer = new AsyncEventingBasicConsumer(this.channel);
        this.consumer.ReceivedAsync += async (model, ea) =>
        {
            if (!await this.TryEnterAsync())
                return;

            try
            {
                var jsonBody = Encoding.UTF8.GetString(ea.Body.Span);
                //Console.WriteLine($"RpcResponse, MessageId: {message.MessageId}, ReplyTo:{ea.BasicProperties.ReplyTo}, RoutingKey:{ea.RoutingKey}, DateTime: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
                await this.parent.ProcessMessage(new Message
                {
                    MessageId = ea.BasicProperties.MessageId,
                    Type = ea.BasicProperties.Type,
                    Body = jsonBody
                });
                await this.channel.BasicAckAsync(ea.DeliveryTag, false);
            }
            catch (Exception ex)
            {
                this.logger.LogTagError("RabbitConsumer", ex, $"BindRpcResultHandler，处理RPC结果失败, ConsumerId: {this.ConsumerId}");
                await this.SafeNack(this.channel, ea.DeliveryTag);
            }
            finally
            {
                await this.ExitAsync();
            }
        };
        this.consumerTag = await this.channel.BasicConsumeAsync(this.QueueName, false, this.consumer);
    }
    private async Task BindTransferHandler()
    {
        this.consumer = new AsyncEventingBasicConsumer(this.channel);
        this.consumer.ReceivedAsync += async (model, ea) =>
        {
            if (!await this.TryEnterAsync())
                return;
            try
            {
                var jsonBody = Encoding.UTF8.GetString(ea.Body.Span);
                var headers = ea.BasicProperties.Headers;
                string exchange = null, routingKey = null, traceId = null;
                if (headers.TryGetValue("Exchange", out var exchangeBytes))
                    exchange = Encoding.UTF8.GetString((byte[])exchangeBytes);
                if (headers.TryGetValue("RoutingKey", out var routingKeyBytes))
                    routingKey = Encoding.UTF8.GetString((byte[])routingKeyBytes);
                if (headers.TryGetValue("TraceId", out var traceIdBytes))
                    traceId = Encoding.UTF8.GetString((byte[])traceIdBytes);

                await this.parent.ProcessMessage(new Message
                {
                    MessageId = ea.BasicProperties.MessageId,
                    Type = ea.BasicProperties.Type,
                    Exchange = exchange,
                    RoutingKey = routingKey,
                    TraceId = traceId,
                    ReplyTo = ea.BasicProperties.ReplyTo,
                    Body = jsonBody,
                    Waiter = new(TaskCreationOptions.RunContinuationsAsynchronously)
                });
                await this.channel.BasicAckAsync(ea.DeliveryTag, false);
            }
            catch (Exception ex)
            {
                this.logger.LogTagError("RabbitConsumer", ex, "转发消息失败");
                await this.SafeNack(this.channel, ea.DeliveryTag);
            }
            finally
            {
                await this.ExitAsync();
            }
        };
        this.consumerTag = await this.channel.BasicConsumeAsync(this.QueueName, false, this.consumer);
    }
    private Func<string, Task<string>> CreateConsumerHandler(IServiceProvider serviceProvider, MethodInfo methodInfo)
    {
        var targetType = methodInfo.DeclaringType;
        var target = serviceProvider.GetService(targetType);
        var methodExecutor = ObjectMethodExecutor.Create(methodInfo, targetType.GetTypeInfo());
        var messageType = methodInfo.GetParameters().FirstOrDefault().ParameterType;
        var returnType = methodInfo.ReturnType;
        var isVoid = returnType == typeof(void) || returnType == typeof(Task) || returnType == typeof(ValueTask);
        Func<string, Task<string>> consumerHandler = null;
        Func<string, object> parametersGetter = messageType == typeof(string) ? f => f : f => TheaJsonSerializer.Deserialize(f, messageType);
        if (isVoid)
        {
            consumerHandler = methodExecutor.IsMethodAsync ? async message =>
            {
                var parameters = parametersGetter.Invoke(message);
                await methodExecutor.ExecuteAsync(target, [parameters]);
                return null;
            }
            : message =>
            {
                var parameters = parametersGetter.Invoke(message);
                methodExecutor.Execute(target, [parameters]);
                return Task.FromResult<string>(null);
            };
        }
        else
        {
            Func<object, string> resultGetter = returnType == typeof(string) ? f => f.ToString() : f => f.ToJson();
            if (methodExecutor.IsMethodAsync)
            {
                consumerHandler = async message =>
                {
                    var parameters = parametersGetter.Invoke(message);
                    var result = await methodExecutor.ExecuteAsync(target, [parameters]);
                    return resultGetter.Invoke(result);
                };
            }
            else
            {
                consumerHandler = message =>
                {
                    var parameters = parametersGetter.Invoke(message);
                    var result = methodExecutor.Execute(target, [parameters]);
                    return Task.FromResult(resultGetter.Invoke(result));
                };
            }
        }
        return consumerHandler;
    }
    private Task<bool> TryEnterAsync()
    {
        lock (this.stateSyncRoot)
        {
            if (this.state != 1)
                return Task.FromResult(false);

            Interlocked.Increment(ref this.workers);
            return Task.FromResult(true);
        }
    }
    private Task ExitAsync()
    {
        lock (this.stateSyncRoot)
        {
            var remainingWorkers = Interlocked.Decrement(ref this.workers);
            if (remainingWorkers > 0) return Task.CompletedTask;
            if (remainingWorkers < 0)
                throw new InvalidOperationException($"RabbitConsumer workers小于0，QueueName: {this.QueueName}, ConsumerId: {this.ConsumerId}");
            if (this.state is 0 or 2)
                this.workersWaiter?.TrySetResult(true);
            return Task.CompletedTask;
        }
    }
}