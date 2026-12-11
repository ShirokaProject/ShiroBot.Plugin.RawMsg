# NtProto message schema

`im/msg/OlPushService.proto` and `nt/options.proto` are copied without modifications from the user supplied `NtProto (1).7z` archive. Only the message schema and its import are needed by this plugin; the archive does not contain a chat plugin implementation.

The collection's GNU GPL v2 license is preserved in `LICENSE`.

The build generates C# descriptors for `trpc.msg.olpush`; the plugin reads the original Protobuf wire data to retain unknown fields and repeated occurrences in both JSON views.
