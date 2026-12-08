using System.Reflection;
using ShiroBot.Model.QQ;
using ShiroBot.Plugin.RawMsg;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

await CurrentAndQuotedCommandsUseRawApi();
await CurrentAndQuotedCommandsFallbackToModels();
await UnavailableRawMessagesFallbackToModels();
await ModelLookupFailuresKeepCurrentModel();
await MissingCapabilityAndForwardFailureRemainReadable();
Console.WriteLine("RawMsg raw-text priority, current/quoted model fallback, unavailable raw/model queries, polymorphic fields and send fallback checks passed (offline).");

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
        if (!raw.Targets.SequenceEqual(["42", "41"]) || forwards.Messages.Count != 2 || forwards.Lookups.Count != 0)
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

static string ForwardedText(ForwardApi api) => string.Concat(api.Messages.Single().Messages
    .SelectMany(m => m.Segments).Cast<QOutgoingText>().Select(s => s.Text));

static async Task CurrentAndQuotedCommandsFallbackToModels()
{
    foreach (var quote in new[] { false, true })
    {
        var api = new ForwardApi();
        var plugin = new Plugin();
        await plugin.OnLoad(CreateContext(null, api));
        try
        {
            await ((IBotEventSubscriber)plugin).OnEventAsync(Command(quote));
            var target = quote ? "41" : "42";
            var report = ForwardedText(api);
            if (!api.Lookups.SequenceEqual([target]) ||
                !report.StartsWith(quote ? "== 被引用消息 41 ==" : "== 本条消息 ==", StringComparison.Ordinal) ||
                !report.Contains($"MessageId: \"{target}\"", StringComparison.Ordinal) ||
                !report.Contains($"Text: \"model text {target}\"", StringComparison.Ordinal) ||
                !report.Contains("QGroupMessage {", StringComparison.Ordinal) ||
                !report.Contains("QIncomingImage {", StringComparison.Ordinal) ||
                !report.Contains("ResourceId: \"fixture-resource\"", StringComparison.Ordinal))
                throw new Exception("Missing raw API did not preserve the requested QQ model and polymorphic segment properties.");
            if (report.Contains("-- MessageEvent（通用模型）--", StringComparison.Ordinal) != !quote ||
                (!quote && !report.Contains("Platform: \"qq\"", StringComparison.Ordinal)) ||
                (quote && report.Contains("#rawmsg", StringComparison.Ordinal)))
                throw new Exception("Current event was dropped or the command event was presented as the quoted message.");
        }
        finally { await plugin.OnUnload(); }
    }
}

static async Task UnavailableRawMessagesFallbackToModels()
{
    foreach (var scenario in new[] { "null", "empty", "whitespace", "unsupported", "failed" })
    {
        var raw = new RawApi
        {
            Result = scenario switch { "empty" => "", "whitespace" => " \n\t", _ => null },
            Failure = scenario switch
            {
                "unsupported" => new NotSupportedException(),
                "failed" => new IOException("fixture raw failure"),
                _ => null
            }
        };
        var api = new ForwardApi { Reject = true };
        var replies = new List<string>();
        var plugin = new Plugin();
        await plugin.OnLoad(CreateContext(raw, api, replies));
        try
        {
            await ((IBotEventSubscriber)plugin).OnEventAsync(Command(quote: true));
            var report = string.Concat(replies);
            if (!raw.Targets.SequenceEqual(["41"]) || !api.Lookups.SequenceEqual(["41"]) ||
                !report.StartsWith("== 被引用消息 41 ==", StringComparison.Ordinal) ||
                !report.Contains("Text: \"model text 41\"", StringComparison.Ordinal) ||
                report.Contains("MessageId: \"42\"", StringComparison.Ordinal) || report.Contains("#rawmsg", StringComparison.Ordinal))
                throw new Exception($"Unavailable raw message ({scenario}) did not fall back to the quoted model through text delivery.");
            if ((scenario == "failed") != report.Contains("IOException: fixture raw failure", StringComparison.Ordinal))
                throw new Exception("Raw query failure diagnostic was lost or appeared in an unrelated fallback.");
        }
        finally { await plugin.OnUnload(); }
    }
}

static async Task ModelLookupFailuresKeepCurrentModel()
{
    foreach (var scenario in new[] { "missing", "unsupported", "failed" })
    {
        var api = new ForwardApi
        {
            ReadModel = _ => scenario switch
            {
                "unsupported" => throw new NotSupportedException(),
                "failed" => throw new IOException("fixture model failure"),
                _ => Task.FromResult<QIncomingMessage?>(null)
            }
        };
        var plugin = new Plugin();
        await plugin.OnLoad(CreateContext(null, api));
        try
        {
            await ((IBotEventSubscriber)plugin).OnEventAsync(Command());
            var report = ForwardedText(api);
            var diagnostic = scenario switch
            {
                "unsupported" => "适配器不支持 GetMessageAsync",
                "failed" => "获取失败：IOException: fixture model failure",
                _ => "未找到该消息"
            };
            if (!api.Lookups.SequenceEqual(["42"]) || !report.Contains(diagnostic, StringComparison.Ordinal) ||
                !report.Contains("MessageId: \"42\"", StringComparison.Ordinal) ||
                !report.Contains("Text: \"#rawmsg\"", StringComparison.Ordinal))
                throw new Exception("A failed model query hid the current event or lost its diagnostic.");
        }
        finally { await plugin.OnUnload(); }
    }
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
        var report = string.Concat(replies);
        if (!report.Contains("当前适配器未实现 IQMessageApi", StringComparison.Ordinal) ||
            !report.Contains("-- MessageEvent（通用模型）--", StringComparison.Ordinal) ||
            !report.Contains("MessageId: \"42\"", StringComparison.Ordinal) ||
            !report.Contains("Text: \"#rawmsg\"", StringComparison.Ordinal))
            throw new Exception("Missing adapter APIs hid the available current message model.");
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
    internal string? Result { get; init; } = DebugText;
    internal Exception? Failure { get; init; }
    public Task<string?> GetRawMessageAsync(QMessageScene scene, string peerId, string messageId, CancellationToken cancellationToken = default)
    {
        if (scene != QMessageScene.Group || peerId != "100") throw new Exception("RawMsg requested the wrong conversation.");
        Targets.Add(messageId);
        return Failure is null ? Task.FromResult(Result) : Task.FromException<string?>(Failure);
    }
}

internal sealed class ForwardApi : IQMessageApi
{
    internal List<QOutgoingForward> Messages { get; } = [];
    internal List<string> Lookups { get; } = [];
    internal bool Reject { get; init; }
    internal Func<string, Task<QIncomingMessage?>>? ReadModel { get; init; }
    public Task<QIncomingMessage?> GetMessageAsync(QMessageScene scene, string peerId, string messageId,
        CancellationToken cancellationToken = default)
    {
        if (scene != QMessageScene.Group || peerId != "100") throw new Exception("RawMsg queried the wrong model conversation.");
        Lookups.Add(messageId);
        return ReadModel is not null ? ReadModel(messageId) : Task.FromResult<QIncomingMessage?>(new QGroupMessage
        {
            PeerId = peerId, MessageId = messageId, SenderId = "456",
            Group = new QGroup { GroupId = peerId, GroupName = "fixture group" },
            GroupMember = new QGroupMember { GroupId = peerId, UserId = "456", Card = "fixture card" },
            Segments = [new QIncomingText("model text " + messageId),
                new QIncomingImage("fixture-resource", "https://example.test/image.png")]
        });
    }
    public Task<string> SendMessageAsync(QMessageScene scene, string peerId, IReadOnlyList<QOutgoingSegment> segments,
        CancellationToken cancellationToken = default)
    {
        if (Reject) throw new IOException("fixture rejected forward");
        if (scene != QMessageScene.Group || peerId != "100") throw new Exception("RawMsg replied to the wrong conversation.");
        Messages.Add((QOutgoingForward)segments.Single());
        return Task.FromResult("sent");
    }
}
