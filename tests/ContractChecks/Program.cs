using System.Reflection;
using ShiroBot.Model.QQ;
using ShiroBot.Plugin.RawMsg;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

await CurrentAndQuotedCommandsUseRawApi();
await MissingCapabilityAndForwardFailureRemainReadable();
Console.WriteLine("RawMsg current/quoted commands, QQ-only routing, opaque adapter debug text fidelity and send fallback checks passed (offline).");

static MessageEvent Command(bool quote = false) => new()
{
    Platform = "qq", SelfId = "999", InstanceId = "qq-main", MessageId = "42",
    Channel = Channel.Group("100"), Sender = new User("123"),
    Segments = quote ? [new QuoteSegment("41"), new TextSegment("#rawmsg")] : [new TextSegment("#rawmsg")]
};

static async Task CurrentAndQuotedCommandsUseRawApi()
{
    var raw = new RawApi();
    var forwards = new ForwardApi();
    var context = CreateContext(raw, forwards);
    var plugin = new Plugin();
    await plugin.OnLoad(context);
    var subscriber = (IBotEventSubscriber)plugin;
    try
    {
        await subscriber.OnEventAsync(Command());
        await subscriber.OnEventAsync(Command(quote: true));
        await subscriber.OnEventAsync(Command() with { Platform = "telegram" });
        if (!raw.Targets.SequenceEqual(["42", "41"]) || forwards.Messages.Count != 2)
            throw new Exception("#rawmsg did not read the current/quoted message through IQRawMessageApi or handled another platform.");
        foreach (var sent in forwards.Messages)
        {
            var report = string.Concat(sent.Messages.SelectMany(m => m.Segments).Cast<QOutgoingText>().Select(s => s.Text));
            if (sent.Messages.Count < 2 || sent.Messages.Any(m => m.UserId != "999" || m.Segments.Cast<QOutgoingText>().Any(s => s.Text.Length > 2000)) ||
                report != RawApi.DebugText)
                throw new Exception("RawMsg changed the adapter debug text or exceeded chunk boundaries.");
        }
    }
    finally { await plugin.OnUnload(); }
}

static async Task MissingCapabilityAndForwardFailureRemainReadable()
{
    var replies = new List<string>();
    var context = CreateContext(null, null, replies);
    var plugin = new Plugin();
    await plugin.OnLoad(context);
    try
    {
        await ((IBotEventSubscriber)plugin).OnEventAsync(Command());
        if (!replies.Single().Contains("未实现 IQRawMessageApi", StringComparison.Ordinal))
            throw new Exception("Missing raw-message capability was not explained.");
    }
    finally { await plugin.OnUnload(); }

    replies.Clear();
    context = CreateContext(new RawApi(), new ForwardApi { Reject = true }, replies);
    plugin = new Plugin();
    await plugin.OnLoad(context);
    try
    {
        await ((IBotEventSubscriber)plugin).OnEventAsync(Command());
        if (string.Concat(replies) != RawApi.DebugText)
            throw new Exception("Failed forward send did not fall back to text replies.");
    }
    finally { await plugin.OnUnload(); }
}

static IBotContext CreateContext(IQRawMessageApi? raw, IQMessageApi? forward, List<string>? replies = null)
{
    var config = Proxy.Create<IConfigContext>((method, _) => method.Name == "Load"
        ? Activator.CreateInstance(method.GetGenericArguments()[0]) : throw new Exception("Unexpected config operation."));
    var message = Proxy.Create<IMessageContext>((method, args) =>
    {
        if (method.Name != "SendMessageAsync" && method.Name != "ReplyAsync")
            throw new Exception("Unexpected message operation: " + method.Name);
        replies?.Add(args[1] is string text ? text
            : string.Concat(((IReadOnlyList<MessageSegment>)args[1]!).OfType<TextSegment>().Select(s => s.Text)));
        return Task.FromResult(new SentMessage("sent"));
    });
    return Proxy.Create<IBotContext>((method, _) => method.Name switch
    {
        "get_Config" => config,
        "get_Message" => message,
        "GetAdapterExtension" => method.GetGenericArguments()[0] == typeof(IQRawMessageApi) ? raw : forward,
        _ => throw new Exception("Unexpected context operation: " + method.Name)
    });
}

public class Proxy : DispatchProxy
{
    private Func<MethodInfo, object?[], object?> _invoke = null!;
    public static T Create<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
    {
        var result = Create<T, Proxy>();
        ((Proxy)(object)result)._invoke = invoke;
        return result;
    }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _invoke(targetMethod!, args ?? []);
}

internal sealed class RawApi : IQRawMessageApi
{
    internal static readonly string DebugText = "Adapter-specific raw message debug output\n" +
        string.Concat(Enumerable.Repeat("任意格式：{\"value\":\"协议端自行决定\"}\n", 100)) + "Original bytes: AQID/w==";
    internal List<string> Targets { get; } = [];
    public Task<string?> GetRawMessageAsync(QMessageScene scene, string peerId, string messageId, CancellationToken cancellationToken = default)
    {
        if (scene != QMessageScene.Group || peerId != "100") throw new Exception("RawMsg requested the wrong conversation.");
        Targets.Add(messageId);
        return Task.FromResult<string?>(DebugText);
    }
}

internal sealed class ForwardApi : IQMessageApi
{
    internal List<QOutgoingForward> Messages { get; } = [];
    internal bool Reject { get; init; }
    public Task<string> SendMessageAsync(QMessageScene scene, string peerId, IReadOnlyList<QOutgoingSegment> segments,
        CancellationToken cancellationToken = default)
    {
        if (Reject) throw new IOException("fixture rejected forward");
        if (scene != QMessageScene.Group || peerId != "100") throw new Exception("RawMsg replied to the wrong conversation.");
        Messages.Add((QOutgoingForward)segments.Single());
        return Task.FromResult("sent");
    }
}
