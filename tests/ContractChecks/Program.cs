using System.Reflection;
using System.Text.Json;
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
await OfficialCommandsDumpCurrentAndQuotedModels();
await OfficialQuoteLookupFailuresKeepReferenceInfo();
Console.WriteLine("RawMsg raw-text priority, current/quoted model fallback, official message JSON and quoted lookup, polymorphic fields and send fallback checks passed (offline).");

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

static async Task OfficialCommandsDumpCurrentAndQuotedModels()
{
    Channel[] channels = [Channel.Group("group-openid"), Channel.Direct("user-openid"),
        new("channel-id", ChannelType.Thread) { GuildId = "guild-id" },
        new("guild-dm-id", ChannelType.Other) { GuildId = "guild-id" }];
    foreach (var channel in channels)
    foreach (var quote in new[] { false, true })
    {
        var raw = new RawApi();
        var native = new ForwardApi();
        var replies = new List<string>();
        var lookups = new List<MessageReference>();
        var replyTargets = new List<MessageEvent>();
        var current = Command(quote) with
        {
            Platform = "qq-official", InstanceId = "official-secondary", Channel = channel,
            Raw = JsonSerializer.SerializeToElement(new { id = "42", content = "#rawmsg", official_extra = "current-raw" })
        };
        var quoted = current with
        {
            MessageId = "41", Sender = new User("quoted-user-openid"),
            Segments = [new TextSegment("official quoted text"),
                new ImageSegment("https://example.test/official.png") { ResourceId = "official-resource" }],
            Raw = JsonSerializer.SerializeToElement(new { id = "41", official_extra = new string('界', 2200) })
        };
        var plugin = new Plugin();
        await plugin.OnLoad(CreateContext(raw, native, replies, reference =>
        {
            lookups.Add(reference);
            return Task.FromResult<MessageEvent?>(quoted);
        }, replyTargets));
        try
        {
            var subscriber = (IBotEventSubscriber)plugin;
            await subscriber.OnEventAsync(current);
            await subscriber.OnEventAsync(current with { Platform = "telegram" });
            await subscriber.OnEventAsync(current with { Segments = [new TextSegment("#rawmsg extra")] });
            var report = string.Concat(replies);
            var expected = quote ? quoted : current;
            if (!report.StartsWith(quote ? "== 被引用消息 41 ==" : "== 本条消息 ==", StringComparison.Ordinal) ||
                !report.Contains("-- MessageEvent（QQ 官方模型", StringComparison.Ordinal) ||
                !report.Contains("Platform: \"qq-official\"", StringComparison.Ordinal) ||
                !report.Contains($"Raw: {((JsonElement)expected.Raw!).GetRawText()}", StringComparison.Ordinal) ||
                report.Contains("QIncomingMessage", StringComparison.Ordinal) ||
                replies.Any(text => text.Length > 2000) || replyTargets.Count != replies.Count ||
                replyTargets.Any(target => !ReferenceEquals(target, current)))
                throw new Exception("Official command lost raw JSON, chunk fidelity, reply context or platform/command routing.");
            if (quote && (!report.Contains("Text: \"official quoted text\"", StringComparison.Ordinal) ||
                !report.Contains("ResourceId: \"official-resource\"", StringComparison.Ordinal) ||
                report.Contains("#rawmsg", StringComparison.Ordinal) || replies.Count < 2))
                throw new Exception("Official quoted command did not preserve the requested model and polymorphic segment fields.");
            if ((quote && !lookups.SequenceEqual([new MessageReference("official-secondary", channel, "41")])) ||
                (!quote && lookups.Count != 0) || raw.Targets.Count != 0 || native.Lookups.Count != 0 || native.Messages.Count != 0)
                throw new Exception("Official command used native QQ APIs or queried the wrong source instance/conversation.");
        }
        finally { await plugin.OnUnload(); }
    }
}

static async Task OfficialQuoteLookupFailuresKeepReferenceInfo()
{
    foreach (var scenario in new[] { "missing", "unsupported", "failed" })
    {
        var replies = new List<string>();
        var lookups = new List<MessageReference>();
        var command = Command() with
        {
            Platform = "qq-official", InstanceId = "official-main", Channel = Channel.Group("group-openid"),
            Segments = [new QuoteSegment("uncached-message") { Preview = "available quote preview" }, new TextSegment("#rawmsg")],
            Raw = JsonSerializer.SerializeToElement(new { command_payload = "must-not-appear" })
        };
        var plugin = new Plugin();
        await plugin.OnLoad(CreateContext(null, null, replies, reference =>
        {
            lookups.Add(reference);
            return scenario switch
            {
                "unsupported" => throw new NotSupportedException(),
                "failed" => throw new IOException("fixture official lookup failure"),
                _ => Task.FromResult<MessageEvent?>(null)
            };
        }));
        try
        {
            await ((IBotEventSubscriber)plugin).OnEventAsync(command);
            var report = string.Concat(replies);
            var diagnostic = scenario switch
            {
                "unsupported" => "适配器不支持 GetMessageAsync",
                "failed" => "获取失败：IOException: fixture official lookup failure",
                _ => "未找到该消息，可能未缓存或缓存已过期"
            };
            if (!lookups.SequenceEqual([new MessageReference("official-main", command.Channel, "uncached-message")]) ||
                !report.StartsWith("== 被引用消息 uncached-message ==", StringComparison.Ordinal) ||
                !report.Contains(diagnostic, StringComparison.Ordinal) ||
                !report.Contains("Preview: \"available quote preview\"", StringComparison.Ordinal) ||
                report.Contains("#rawmsg", StringComparison.Ordinal) || report.Contains("must-not-appear", StringComparison.Ordinal) ||
                report.Contains("MessageEvent {", StringComparison.Ordinal))
                throw new Exception("Failed official lookup lost reference details or showed the command as the quoted message.");
        }
        finally { await plugin.OnUnload(); }
    }
}

static IBotContext CreateContext(IQRawMessageApi? raw, IQMessageApi? forward, List<string>? replies = null,
    Func<MessageReference, Task<MessageEvent?>>? readMessage = null, List<MessageEvent>? replyTargets = null)
{
    var config = Proxy.Create<IConfigContext>((method, _) => method.Name == "Load"
        ? Activator.CreateInstance(method.GetGenericArguments()[0]) : throw new Exception("Unexpected config operation."));
    var message = Proxy.Create<IMessageContext>((method, args) =>
    {
        if (method.Name == "GetMessageAsync")
            return readMessage?.Invoke((MessageReference)args[0]!) ?? throw new Exception("Unexpected model query.");
        if (method.Name != "SendMessageAsync" && method.Name != "ReplyAsync")
            throw new Exception("Unexpected message operation: " + method.Name);
        if (replyTargets is not null) replyTargets.Add((MessageEvent)args[0]!);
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
