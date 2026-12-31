using System.Reflection;
using System.Text.Json;
using ShiroBot.Model.QQ;
using ShiroBot.Plugin.RawMsg;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Google.Protobuf;

await CurrentAndQuotedCommandsUseRawApi();
await RelativeCommandsSelectHistory();
await LiveCaptureCountsAfterPrompt();
await CurrentAndQuotedCommandsFallbackToModels();
await UnavailableRawMessagesFallbackToModels();
await ModelLookupFailuresKeepCurrentModel();
await MissingCapabilityAndForwardFailureRemainReadable();
await OfficialCommandsDumpCurrentAndQuotedModels();
await OfficialQuoteLookupFailuresKeepReferenceInfo();
await ProtobufForwardsContainOriginalIncomingSegmentsAndThreeExpandableCards();
await ProtobufForwardFailuresPreserveRawText();
await OriginalLookupFailuresNeverShowQuotedCommand();
ProtobufViewsPreserveWireFieldsAndCompleteContent();
ProtobufViewsRejectInvalidReports();
ProtobufViewsKeepPackedAndUnknownWireTypes();
await TextFallbackKeepsEmojiAtChunkBoundary();
Console.WriteLine("RawMsg contract checks passed (offline): original message + incoming segments + three expandable Protobuf cards, complete/unknown/repeated fields, current/quoted lookup, model/official fallbacks and send failure.");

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

static async Task RelativeCommandsSelectHistory()
{
    var raw = new RawApi { Result = ProtobufReport(ProtobufFixture()) };
    var api = new ForwardApi();
    var replies = new List<string>();
    var plugin = new Plugin();
    await plugin.OnLoad(CreateContext(raw, api, replies));
    try
    {
        var subscriber = (IBotEventSubscriber)plugin;
        async Task Send(string arg, string? anchor) => await subscriber.OnEventAsync(Command() with
        {
            MessageId = "90",
            Segments = anchor is null ? [new TextSegment("#rawmsg " + arg)]
                : [new QuoteSegment(anchor), new TextSegment("#rawmsg " + arg)]
        });

        await Send("-1", "42");
        await Send("1", "42");
        await Send("+1", "42");
        await Send("+2", "42");
        await Send("-2", "42");
        await Send("-1", null);
        string[] expected = ["40", "45", "45", "75", "12", "75"];
        if (!raw.Targets.SequenceEqual(expected) || !api.Lookups.SequenceEqual(expected) ||
            api.Messages.Count != expected.Length || replies.Count != 0)
            throw new Exception("Relative command selected inconsistent raw or original messages.");

        await Send("+1", "75");
        await Send("-1", "1");
        await Send("-101", "42");
        await Send("+1", "invalid");
        if (replies.Count != 4 || !raw.Targets.SequenceEqual(expected))
            throw new Exception("Invalid or missing relative target fell back to another message.");
    }
    finally { await plugin.OnUnload(); }
}

static async Task LiveCaptureCountsAfterPrompt()
{
    var raw = new RawApi { Result = ProtobufReport(ProtobufFixture()) };
    var api = new ForwardApi();
    var replies = new List<string>();
    var plugin = new Plugin();
    var prompt = new TaskCompletionSource<SentMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    await plugin.OnLoad(CreateContext(raw, api, replies, sendReply: () => prompt.Task));
    try
    {
        var subscriber = (IBotEventSubscriber)plugin;
        MessageEvent Incoming(string id, string text) => Command() with
        {
            MessageId = id, Segments = [new TextSegment(text)]
        };

        var starting = subscriber.OnEventAsync(Incoming("42", "#rawmsg +2"));
        await subscriber.OnEventAsync(Incoming("50", "before acknowledgement"));
        prompt.SetResult(new SentMessage("44"));
        await starting;
        if (replies.Count != 1 || !replies[0].Contains("第 2 条"))
            throw new Exception("Missing capture acknowledgement.");
        await subscriber.OnEventAsync(Incoming("43", "delayed"));
        await subscriber.OnEventAsync(Incoming("44", "prompt"));
        await subscriber.OnEventAsync(Incoming("45", "bot") with { Sender = new User("999") });
        await subscriber.OnEventAsync(Incoming("46", "other group") with { Channel = Channel.Group("101") });
        await subscriber.OnEventAsync(Incoming("47", "other instance") with { InstanceId = "other" });
        await subscriber.OnEventAsync(Incoming("48", "first"));
        await subscriber.OnEventAsync(Incoming("48", "duplicate"));
        await subscriber.OnEventAsync(Incoming("49", "") with
        {
            Sender = new User("456"), Segments = [new QuoteSegment("31"), new TextSegment("second")]
        });
        await subscriber.OnEventAsync(Incoming("51", "after capture"));
        if (!raw.Targets.SequenceEqual(["49"]) || !api.Lookups.SequenceEqual(["49"]) || api.Messages.Count != 1)
            throw new Exception("Capture must report the Nth new message itself exactly once.");

        await subscriber.OnEventAsync(Incoming("52", "#rawmsg 3"));
        await subscriber.OnEventAsync(Incoming("53", "#rawmsg 1"));
        await subscriber.OnEventAsync(Incoming("54", "") with { Segments = [] });
        if (!raw.Targets.SequenceEqual(["49", "54"]) || replies.Count != 3)
            throw new Exception("Replacement capture did not select the next non-text message.");

        await subscriber.OnEventAsync(Incoming("55", "#rawmsg 1") with { Platform = "qq-official" });
        await subscriber.OnEventAsync(Incoming("56", "") with
        {
            Platform = "qq-official", Segments = [new QuoteSegment("31"), new TextSegment("live official")]
        });
        if (!string.Concat(replies.Skip(4)).Contains("live official"))
            throw new Exception("Official capture followed a quote instead of dumping the new message.");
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

static byte[] ProtobufFixture()
{
    var text = new string('界', 9000) + " 😀 ending";
    var message = new Trpc.Msg.Olpush.Msg
    {
        RoutingHead = new Trpc.Msg.Olpush.RoutingHead { FromUin = ulong.MaxValue, ToUin = 999 },
        ContentHead = new Trpc.Msg.Olpush.ContentHead { Seq = 41, Time = 1796649786 },
        Body = new Trpc.Msg.Olpush.MsgBody
        {
            RichText = new Trpc.Msg.Olpush.RichText
            {
                Elems = { new Trpc.Msg.Olpush.Elem { Text = new Trpc.Msg.Olpush.Text { Str = ByteString.CopyFromUtf8(text) } } }
            },
            Content = ByteString.CopyFrom([0xFF, 0x00, 0x80])
        }
    };
    using var stream = new MemoryStream();
    message.WriteTo(stream);
    using var output = new CodedOutputStream(stream, leaveOpen: true);
    output.WriteTag(999, WireFormat.WireType.Varint);
    output.WriteUInt64(7);
    output.WriteTag(999, WireFormat.WireType.Varint);
    output.WriteUInt64(8);
    output.Flush();
    return stream.ToArray();
}

static string ProtobufReport(byte[] payload) => "== QQ 原始 Protobuf 消息 41 ==\nScene: Group; Peer: 100\n" +
    "trpc.msg.olpush.Msg { ... }\n-- 原始 Msg / Base64 --\n" + Convert.ToBase64String(payload);

static async Task ProtobufForwardsContainOriginalIncomingSegmentsAndThreeExpandableCards()
{
    foreach (var quote in new[] { false, true })
    foreach (var scene in new[] { QMessageScene.Group, QMessageScene.Friend, QMessageScene.Temp })
    {
        var time = DateTimeOffset.FromUnixTimeSeconds(1796649786);
        var raw = new RawApi { Result = ProtobufReport(ProtobufFixture()), ExpectedScene = scene };
        var api = new ForwardApi { ExpectedScene = scene, ReadModel = id => Task.FromResult<QIncomingMessage?>(new QGroupMessage
        {
            PeerId = "100", MessageId = id, SenderId = "456", Time = time,
            Group = new QGroup { GroupId = "100" }, GroupMember = new QGroupMember { GroupId = "100", UserId = "456", Card = "original sender" },
            Segments = [new QIncomingText("original message " + id), new QIncomingImage("image", "https://example.test/image.png")
                { Summary = "[原图]", SubType = "sticker" }, new QIncomingForward("source-forward") { Title = "source chat", Summary = "source footer",
                    Preview = quote ? ["custom preview"] : [] },
                .. Enumerable.Range(0, 55).Select(i => new QIncomingText($"incoming segment {i}"))]
        }) };
        var command = Command(quote) with { Channel = new Channel("100", scene switch
        {
            QMessageScene.Friend => ChannelType.Direct, QMessageScene.Temp => ChannelType.Other, _ => ChannelType.Group
        }) };
        var plugin = new Plugin();
        await plugin.OnLoad(CreateContext(raw, api));
        try
        {
            await ((IBotEventSubscriber)plugin).OnEventAsync(command);
            var target = quote ? "41" : "42";
            var forward = api.Messages.Single();
            if (forward.Summary is not null)
                throw new Exception("The outer Protobuf forward must use the adapter's default summary.");
            if (forward.Messages.Count != 5 || !raw.Targets.SequenceEqual([target]) || !api.Lookups.SequenceEqual([target]))
                throw new Exception("Expected the requested original message, the incoming segments card and three Protobuf cards from one lookup.");
            var original = forward.Messages[0];
            if (original.UserId != "456" || original.SenderName != "original sender" || original.Time != time ||
                original.Segments[0] is not QOutgoingText { Text: var sourceText } || sourceText != "original message " + target ||
                original.Segments[1] is not QOutgoingImage { Uri: "https://example.test/image.png", Summary: "[原图]", SubType: "sticker" })
                throw new Exception("The first node lost original sender, timestamp, text or image.");
            var source = (QOutgoingForward)original.Segments[2];
            if (source.Title != "source chat" || source.Summary != "source footer" ||
                (quote ? source.Preview is not ["custom preview"] : source.Preview is not null) ||
                source.Messages.Single().SenderName != "nested sender" ||
                source.Messages.Single().Segments.Single() is not QOutgoingText { Text: "nested original" } ||
                !api.ForwardLookups.SequenceEqual(["source-forward"]))
                throw new Exception("The first node failed to preserve the original nested chat history.");
            var incoming = (QOutgoingForward)forward.Messages[1].Segments.Single();
            var incomingText = string.Concat(incoming.Messages.SelectMany(m => m.Segments).Cast<QOutgoingText>().Select(t => t.Text)).ReplaceLineEndings("\n");
            if (incoming.Title != "原始 Incoming Segments" || incoming.Summary != "QIncomingSegment" ||
                !incomingText.Contains($"[0] QIncomingText {{\n  Text: \"original message {target}\"", StringComparison.Ordinal) ||
                !incomingText.Contains("ResourceId: \"image\"", StringComparison.Ordinal) ||
                !incomingText.Contains("TempUrl: \"https://example.test/image.png\"", StringComparison.Ordinal) ||
                !incomingText.Contains("ForwardId: \"source-forward\"", StringComparison.Ordinal) ||
                !incomingText.Contains("[57] QIncomingText", StringComparison.Ordinal) ||
                !incomingText.Contains("incoming segment 54", StringComparison.Ordinal) ||
                incomingText.Contains("#rawmsg", StringComparison.Ordinal) ||
                incoming.Messages.Count < 2 ||
                incoming.Messages.Any(m => m.Segments.Cast<QOutgoingText>().Any(t => t.Text.Length > 2000)))
                throw new Exception("The second node did not preserve the incoming types, fields, target or complete segment order.");
            string[] titles = ["Protobuf Annotated JSON", "Protobuf Decoded JSON", "Protobuf Raw Hex"];
            string[] footers = ["Annotated PB", "Decoded JSON", "Raw Hex"];
            if (!ProtobufViews.TryCreate(raw.Result!, out var views)) throw new Exception("Protobuf fixture could not be decoded.");
            for (var i = 0; i < 3; i++)
            {
                var node = forward.Messages[i + 2];
                var card = node.Segments.Single() as QOutgoingForward ?? throw new Exception("A Protobuf card is not expandable chat history.");
                var content = string.Concat(card.Messages.SelectMany(m => m.Segments).Cast<QOutgoingText>().Select(t => t.Text));
                if (node.UserId != "999" || card.Title != titles[i] || card.Summary != footers[i] ||
                    card.Prompt != $"[{titles[i]}]" || card.Preview is not { Count: 1 } || card.Preview[0].Length > 108 ||
                    content != views[i].Content || card.Messages.Count < 2 ||
                    card.Messages.Any(m => m.Segments.Cast<QOutgoingText>().Any(t => t.Text.Length > 2000)))
                    throw new Exception("Protobuf card order, title, footer, bounded preview or complete chunked content was lost.");
            }
        }
        finally { await plugin.OnUnload(); }
    }
}

static void ProtobufViewsPreserveWireFieldsAndCompleteContent()
{
    var bytes = ProtobufFixture();
    foreach (var report in new[] { ProtobufReport(bytes), ProtobufReport(bytes).Replace("\n", "\r\n"), "Original bytes: " + Convert.ToBase64String(bytes) })
    {
        if (!ProtobufViews.TryCreate(report, out var cards) || cards.Count != 3)
            throw new Exception("Adapter original Base64 was not recognized.");
        using var annotated = JsonDocument.Parse(cards[0].Content);
        using var numeric = JsonDocument.Parse(cards[1].Content);
        if (annotated.RootElement.GetProperty("$schema").GetString() != "trpc.msg.olpush.Msg" ||
            annotated.RootElement.GetProperty("fields")[0].GetProperty("name").GetString() != "routing_head" ||
            annotated.RootElement.GetProperty("fields").EnumerateArray().Count(f => f.GetProperty("number").GetInt32() == 999) != 2 ||
            numeric.RootElement.GetProperty("1").GetProperty("1").GetUInt64() != ulong.MaxValue ||
            !numeric.RootElement.GetProperty("999").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual([7, 8]) ||
            numeric.RootElement.GetProperty("3").GetProperty("1").GetProperty("2").GetProperty("1").GetProperty("1").GetString() != new string('界', 9000) + " 😀 ending" ||
            numeric.RootElement.GetProperty("3").GetProperty("2").GetString() != "FF0080" ||
            !Convert.FromHexString(cards[2].Content).SequenceEqual(bytes))
            throw new Exception("JSON/HEX lost schema fields, unknown/repeated fields, numeric precision, readable bytes or complete content.");
    }
}

static void ProtobufViewsRejectInvalidReports()
{
    foreach (var report in new[] { RawApi.DebugText, "-- 原始 Msg / Base64 --\n%%%", "-- 原始 Msg / Base64 --\nAA==",
        "-- 原始 Msg / Base64 --\nCgU=", "-- 原始 Msg / Base64 --\nCg==", "arbitrary plain text" })
        if (ProtobufViews.TryCreate(report, out var cards) || cards.Count != 0)
            throw new Exception("An invalid or unrelated report produced misleading Protobuf cards.");
}

static void ProtobufViewsKeepPackedAndUnknownWireTypes()
{
    using var stream = new MemoryStream();
    using (var output = new CodedOutputStream(stream, leaveOpen: true))
    {
        output.WriteTag(4, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(ByteString.CopyFrom([0x0A, 0x02, 7, 8])); // packed PrivateVars.feature_ids
        output.WriteTag(900, WireFormat.WireType.Fixed32);
        output.WriteFixed32(0x12345678);
        output.WriteTag(901, WireFormat.WireType.Fixed64);
        output.WriteFixed64(ulong.MaxValue);
        output.WriteTag(902, WireFormat.WireType.StartGroup);
        output.WriteTag(1, WireFormat.WireType.Varint);
        output.WriteUInt64(9);
        output.WriteTag(902, WireFormat.WireType.EndGroup);
        output.WriteTag(903, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(ByteString.CopyFrom([0xFF, 0x00]));
    }
    if (!ProtobufViews.TryCreate(ProtobufReport(stream.ToArray()), out var cards))
        throw new Exception("Valid packed or unknown wire fields prevented Protobuf views.");
    using var numeric = JsonDocument.Parse(cards[1].Content);
    var root = numeric.RootElement;
    if (!root.GetProperty("4").GetProperty("1").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual([7, 8]) ||
        root.GetProperty("900").GetUInt32() != 0x12345678 || root.GetProperty("901").GetUInt64() != ulong.MaxValue ||
        root.GetProperty("902").GetProperty("1").GetInt32() != 9 || root.GetProperty("903").GetString() != "FF00")
        throw new Exception("Packed values, fixed-width numbers, unknown groups or opaque bytes were changed.");
}

static async Task TextFallbackKeepsEmojiAtChunkBoundary()
{
    var report = new string('a', 1999) + "😀" + new string('界', 2000);
    var replies = new List<string>();
    var plugin = new Plugin();
    await plugin.OnLoad(CreateContext(new RawApi { Result = report }, new ForwardApi { Reject = true }, replies));
    try
    {
        await ((IBotEventSubscriber)plugin).OnEventAsync(Command());
        var utf8 = new System.Text.UTF8Encoding(false, true);
        if (string.Concat(replies) != report || replies.Any(text => text.Length > 2000 || utf8.GetString(utf8.GetBytes(text)) != text))
            throw new Exception("Chunking changed the report or split an emoji into invalid Unicode messages.");
    }
    finally { await plugin.OnUnload(); }
}

static async Task ProtobufForwardFailuresPreserveRawText()
{
    var report = ProtobufReport(ProtobufFixture());
    var replies = new List<string>();
    var plugin = new Plugin();
    await plugin.OnLoad(CreateContext(new RawApi { Result = report }, new ForwardApi { Reject = true }, replies));
    try
    {
        await ((IBotEventSubscriber)plugin).OnEventAsync(Command(quote: true));
        if (string.Concat(replies) != report || replies.Any(text => text.Length > 2000))
            throw new Exception("Card send failure did not preserve the complete adapter report in text fallback.");
    }
    finally { await plugin.OnUnload(); }
}

static async Task OriginalLookupFailuresNeverShowQuotedCommand()
{
    foreach (var missing in new[] { true, false })
    {
        var api = new ForwardApi { ReadModel = _ => missing ? Task.FromResult<QIncomingMessage?>(null) : throw new IOException("fixture source unavailable") };
        var plugin = new Plugin();
        await plugin.OnLoad(CreateContext(new RawApi { Result = ProtobufReport(ProtobufFixture()) }, api));
        try
        {
            await ((IBotEventSubscriber)plugin).OnEventAsync(Command(quote: true));
            var forward = api.Messages.Single();
            if (forward.Messages.Count != 5 || forward.Messages[0].Segments.Single() is not QOutgoingText { Text: var text } ||
                !text.Contains("41", StringComparison.Ordinal) || text.Contains("#rawmsg", StringComparison.Ordinal))
                throw new Exception("Unavailable original content hid the cards or displayed the quote command as its source.");
            var incoming = (QOutgoingForward)forward.Messages[1].Segments.Single();
            if (incoming.Title != "原始 Incoming Segments" ||
                incoming.Messages.Single().Segments.Single() is not QOutgoingText { Text: var diagnostic } ||
                !diagnostic.Contains("无法显示", StringComparison.Ordinal) || diagnostic.Contains("#rawmsg", StringComparison.Ordinal) ||
                !api.Lookups.SequenceEqual(["41"]))
                throw new Exception("Missing model needs a diagnostic in the second card, with no second lookup or command substitution.");

        }
        finally { await plugin.OnUnload(); }
    }
}

static IBotContext CreateContext(IQRawMessageApi? raw, IQMessageApi? forward, List<string>? replies = null,
    Func<MessageReference, Task<MessageEvent?>>? readMessage = null, List<MessageEvent>? replyTargets = null,
    Func<Task<SentMessage>>? sendReply = null)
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
        return sendReply?.Invoke() ?? Task.FromResult(new SentMessage("sent"));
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
    internal QMessageScene ExpectedScene { get; init; } = QMessageScene.Group;
    public Task<string?> GetRawMessageAsync(QMessageScene scene, string peerId, string messageId, CancellationToken cancellationToken = default)
    {
        if (scene != ExpectedScene || peerId != "100") throw new Exception("RawMsg requested the wrong conversation.");
        Targets.Add(messageId);
        return Failure is null ? Task.FromResult(Result) : Task.FromException<string?>(Failure);
    }
}

internal sealed class ForwardApi : IQMessageApi
{
    internal List<QOutgoingForward> Messages { get; } = [];
    internal List<string> Lookups { get; } = [];
    internal List<string> ForwardLookups { get; } = [];
    internal bool Reject { get; init; }
    internal QMessageScene ExpectedScene { get; init; } = QMessageScene.Group;
    internal Func<string, Task<QIncomingMessage?>>? ReadModel { get; init; }
    public Task<(IReadOnlyList<QIncomingMessage> Messages, string? NextCursor)> GetHistoryMessagesAsync(
        QMessageScene scene, string peerId, string? cursor = null, int limit = 20,
        CancellationToken cancellationToken = default)
    {
        if (scene != ExpectedScene || peerId != "100") throw new Exception("Wrong history conversation.");
        var end = int.Parse(cursor!);
        IReadOnlyList<QIncomingMessage> messages = new[] { 90, 75, 42, 45, 45, 12, 40 }
            .Where(id => id <= end && id > end - limit)
            .Select(id => (QIncomingMessage)new QGroupMessage
            {
                MessageId = id.ToString(), PeerId = peerId, SenderId = "456",
                Group = new QGroup { GroupId = peerId, GroupName = "fixture group" },
                GroupMember = new QGroupMember { GroupId = peerId, UserId = "456" },
                Segments = []
            }).ToArray();
        return Task.FromResult((messages, (string?)(end - limit).ToString()));
    }

    public Task<QIncomingMessage?> GetMessageAsync(QMessageScene scene, string peerId, string messageId,
        CancellationToken cancellationToken = default)
    {
        if (scene != ExpectedScene || peerId != "100") throw new Exception("RawMsg queried the wrong model conversation.");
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
    public Task<IReadOnlyList<QForwardedIncomingMessage>> GetForwardedMessagesAsync(string forwardId, CancellationToken cancellationToken = default)
    {
        ForwardLookups.Add(forwardId);
        return Task.FromResult<IReadOnlyList<QForwardedIncomingMessage>>([new QForwardedIncomingMessage
        {
            SenderName = "nested sender", Segments = [new QIncomingText("nested original")]
        }]);
    }
    public Task<string> SendMessageAsync(QMessageScene scene, string peerId, IReadOnlyList<QOutgoingSegment> segments,
        CancellationToken cancellationToken = default)
    {
        if (Reject) throw new IOException("fixture rejected forward");
        if (scene != ExpectedScene || peerId != "100") throw new Exception("RawMsg replied to the wrong conversation.");
        Messages.Add((QOutgoingForward)segments.Single());
        return Task.FromResult("sent");
    }
}
