namespace iMobileDevice.Managed.Dvt;

using System.Reflection;

/// <summary>Maps a Task or Task&lt;T&gt; method to an Objective-C selector. A final CancellationToken is local.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DtxMethodAttribute(string selector) : Attribute
{
    public string Selector { get; } = selector;
    public bool ExpectsReply { get; init; } = true;
}

internal class DtxMethodProxy : DispatchProxy
{
    private DtxService service = null!;

    internal static T Bind<T>(DtxService service) where T : class
    {
        var value = Create<T, DtxMethodProxy>();
        ((DtxMethodProxy)(object)value).service = service;
        return value;
    }

    protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.GetCustomAttribute<DtxMethodAttribute>() is not { } method)
            throw new InvalidOperationException("A DTX method requires a DtxMethod attribute.");
        ArgumentException.ThrowIfNullOrWhiteSpace(method.Selector);
        args ??= [];
        bool cancellable = targetMethod.GetParameters().LastOrDefault()?.ParameterType == typeof(CancellationToken);
        var token = cancellable ? (CancellationToken)args[^1]! : default;
        int count = args.Length - (cancellable ? 1 : 0);
        if (method.Selector.Count(c => c == ':') != count)
            throw new ArgumentException("DTX selector arity does not match the method signature.");
        var wire = args.Take(count).Select(v => v as DtxAuxArg ?? DtxAuxArg.Archived(v)).ToArray();
        var result = targetMethod.ReturnType;
        if (result == typeof(Task))
            return method.ExpectsReply ? service.InvokeAsync(method.Selector, wire, token) : service.SendInvocationAsync(method.Selector, wire, token);
        if (!method.ExpectsReply || !result.IsGenericType || result.GetGenericTypeDefinition() != typeof(Task<>))
            throw new InvalidOperationException("DTX methods must return Task or, for replies, Task<T>.");
        return typeof(DtxMethodProxy).GetMethod(nameof(Decode), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(result.GenericTypeArguments[0]).Invoke(null, [service.InvokeAsync(method.Selector, wire, token)])!;
    }

    private static async Task<T> Decode<T>(Task<DtxMessage> request)
    {
        var response = await request.ConfigureAwait(false);
        if (typeof(T) == typeof(DtxMessage)) return (T)(object)response;
        if (response.Payload is T value) return value;
        if (response.Payload == null && default(T) == null) return default!;
        throw new InvalidDataException($"DTX reply does not contain a {typeof(T).Name}.");
    }
}
