using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;

namespace ShiroBot.Plugin.RawMsg;

internal static class OriginalMessage
{
    internal static async Task<(QForwardedMessage Original, IReadOnlyList<QIncomingSegment>? IncomingSegments)> CreateAsync(
        IQMessageApi api, MessageEvent command, string targetId)
    {
        IReadOnlyList<QIncomingSegment>? incomingSegments = null;
        try
        {
            var scene = command.Channel.Type switch
            {
                ChannelType.Direct => QMessageScene.Friend,
                ChannelType.Other => QMessageScene.Temp,
                _ => QMessageScene.Group
            };
            if (await api.GetMessageAsync(scene, command.Channel.Id, targetId) is { } model)
            {
                incomingSegments = model.Segments;
                var name = model switch
                {
                    QGroupMessage group => group.GroupMember.DisplayName,
                    QFriendMessage friend => friend.Friend.Nickname ?? model.SenderId,
                    _ => model.SenderId
                };
                return (new QForwardedMessage(model.SenderId, name,
                    await ConvertSegmentsAsync(api, incomingSegments, new HashSet<string>())) { Time = model.Time }, incomingSegments);
            }
        }
        catch (Exception ex)
        {
            BotLog.Info($"[RawMsg] 原始消息展示失败：{ex.GetType().Name}: {ex.Message}");
        }

        // Quoted commands must never display the command itself as the source message.
        var text = command.GetQuote() is null ? command.GetPlainText() : $"无法读取原始消息 {targetId} 的内容";
        return (new QForwardedMessage(command.GetQuote() is null ? command.Sender.Id : command.SelfId ?? "10000",
            "原始消息", [new QOutgoingText(text)]), incomingSegments);
    }

    private static async Task<IReadOnlyList<QOutgoingSegment>> ConvertSegmentsAsync(IQMessageApi api,
        IReadOnlyList<QIncomingSegment> segments, HashSet<string> visiting)
    {
        var result = new List<QOutgoingSegment>();
        foreach (var segment in segments)
        {
            QOutgoingSegment outgoing = segment switch
            {
                QIncomingText text => new QOutgoingText(text.Text),
                QIncomingMention mention => new QOutgoingMention(mention.UserId),
                QIncomingMentionAll => new QOutgoingMentionAll(),
                QIncomingFace face => new QOutgoingFace(face.FaceId, face.IsLarge),
                QIncomingReply reply => new QOutgoingReply(reply.MessageId),
                QIncomingImage image => new QOutgoingImage(await ResourceUrl(image.TempUrl, image.ResourceId))
                    { Summary = image.Summary, SubType = image.SubType },
                QIncomingRecord record => new QOutgoingRecord(await ResourceUrl(record.TempUrl, record.ResourceId)),
                QIncomingVideo video => new QOutgoingVideo(await ResourceUrl(video.TempUrl, video.ResourceId)),
                QIncomingBubbleVideo video => new QOutgoingBubbleVideo(await ResourceUrl(video.TempUrl, video.ResourceId)),
                QIncomingLightApp app => new QOutgoingLightApp(app.JsonPayload),
                QIncomingForward forward => await ConvertForwardAsync(api, forward, visiting),
                QIncomingFile file => new QOutgoingText($"[文件] {file.FileName} ({file.FileSize} bytes)"),
                QIncomingMarkdown markdown => new QOutgoingText(markdown.Content),
                QIncomingXml xml => new QOutgoingText(xml.XmlPayload),
                QIncomingMarketFace face => new QOutgoingImage(face.Url) { Summary = face.Summary },
                _ => new QOutgoingText($"[无法展示的消息段：{segment.GetType().Name}]")
            };
            result.Add(outgoing);
        }
        if (result.Count == 0) result.Add(new QOutgoingText("[原始消息没有可展示的内容]"));
        return result;

        async Task<string> ResourceUrl(string url, string resourceId) => string.IsNullOrWhiteSpace(url)
            ? await api.GetResourceTempUrlAsync(resourceId) : url;
    }

    private static async Task<QOutgoingSegment> ConvertForwardAsync(IQMessageApi api, QIncomingForward forward,
        HashSet<string> visiting)
    {
        if (string.IsNullOrWhiteSpace(forward.ForwardId))
            return new QOutgoingText("[聊天记录缺少资源引用]");
        if (visiting.Count >= 8 || !visiting.Add(forward.ForwardId))
            return new QOutgoingText("[聊天记录嵌套过深或循环引用]");
        try
        {
            var messages = await api.GetForwardedMessagesAsync(forward.ForwardId);
            if (messages.Count == 0) return new QOutgoingText("[聊天记录内容不可用]");
            var nodes = new List<QForwardedMessage>();
            foreach (var message in messages)
                nodes.Add(new QForwardedMessage("10000", message.SenderName ?? "原始消息",
                    await ConvertSegmentsAsync(api, message.Segments, visiting)) { Time = message.Time });
            return new QOutgoingForward(nodes)
            {
                Title = forward.Title,
                // Incoming forwards default to []. Only null asks the adapter to generate preview rows.
                Preview = forward.Preview is { Count: > 0 } ? forward.Preview : null,
                Summary = forward.Summary
            };
        }
        catch (Exception ex)
        {
            BotLog.Info($"[RawMsg] 原始聊天记录读取失败：{ex.GetType().Name}: {ex.Message}");
            return new QOutgoingText("[聊天记录内容不可用]");
        }
        finally { visiting.Remove(forward.ForwardId); }
    }
}
