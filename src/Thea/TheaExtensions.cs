using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Thea.Json;

namespace Thea;

public static class TheaExtensions
{
    public static T JsonTo<T>(this object obj)
    {
        if (obj == null) return default;
        if (obj is JsonElement element)
            return TheaJsonSerializer.Deserialize<T>(element.GetRawText());
        if (obj is string json)
        {
            if (string.IsNullOrEmpty(json))
                return default;
            return TheaJsonSerializer.Deserialize<T>(json);
        }
        return obj.ConvertTo<T>();
    }
    public static bool TryJsonTo<T>(this object obj, out T result)
    {
        if (obj == null)
        {
            result = default;
            return false;
        }
        try
        {
            if (obj is JsonElement element)
                result = TheaJsonSerializer.Deserialize<T>(element.GetRawText());
            else if (obj is string json)
            {
                if (string.IsNullOrEmpty(json))
                {
                    result = default;
                    return false;
                }
                result = TheaJsonSerializer.Deserialize<T>(json);
            }
            else result = obj.ConvertTo<T>();
            return true;
        }
        catch
        {
            result = default;
            return false;
        }
    }
    public static T ConvertTo<T>(this object obj)
    {
        if (obj == null) return default;
        var targetType = typeof(T);
        var type = obj.GetType();
        if (targetType.IsAssignableFrom(type))
            return (T)obj;
        var underlyingType = Nullable.GetUnderlyingType(targetType);
        if (underlyingType == null) underlyingType = targetType;
        object result = obj;
        if (underlyingType.IsEnum)
        {
            var enumObj = Convert.ChangeType(result, underlyingType.GetEnumUnderlyingType());
            return (T)Enum.ToObject(underlyingType, enumObj);
        }
        return (T)Convert.ChangeType(result, underlyingType);
    }
    public static string ToJson(this object obj)
    {
        if (obj == null) return null;
        return TheaJsonSerializer.Serialize(obj);
    }
    public static T JsonProperty<T>(this object jsonObj, string propertyName)
    {
        if (jsonObj.TryGetProperty<T>(propertyName, out var value))
            return value;
        return default;
    }
    public static bool TryGetProperty<T>(this object jsonObj, string propertyName, out T value)
    {
        if (jsonObj == null)
        {
            value = default;
            return false;
        }
        if (jsonObj is JsonElement element && element.TryGetProperty(propertyName, out var jsonValue))
        {
            value = jsonValue.JsonTo<T>();
            return true;
        }
        value = default;
        return false;
    }
    public static async Task<T> WaitAsync<T>(this TaskCompletionSource<T> tcs, TimeSpan timeout, string exMessage, CancellationToken cancellationToken = default)
    {
        using var cts = new CancellationTokenSource(timeout);
        using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts.Token);
        var message = exMessage ?? $"操作超时, 耗时{timeout.TotalSeconds}s";
        using var ctr = cts.Token.Register(() =>
        {
            if (cts.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                tcs.TrySetException(new TimeoutException(message));
            else tcs.TrySetCanceled(cancellationToken);
        });
        return await tcs.Task;
    }
    public static string ToMd5(this byte[] dataBytes)
    {
        var bytes = MD5.Create().ComputeHash(dataBytes);
        var builder = new StringBuilder();
        for (int i = 0; i < bytes.Length; i++)
        {
            builder.Append(bytes[i].ToString("x2"));
        }
        return builder.ToString().ToLower();
    }
}