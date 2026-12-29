# DragonData Networking

DragonData Networking replicates registered DragonData values and lists with guarded client predictions. It also supports latest-value updates from client to server for frequently changing fields such as player poses. The application supplies reliable, ordered delivery for commands and state frames, and an unreliable channel for latest-value updates.

## Install

DragonData Networking 0.4.0 requires Unity 6.2 or later and DragonData 0.9.0. To install both from Git, add these entries to `dependencies` in `Packages/manifest.json`.

```json
{
  "com.kekchpek.dragon-data": "https://github.com/kekchpek/DragonData.git#v0.9.0",
  "com.kekchpek.dragon-data.networking": "https://github.com/kekchpek/DragonData.git?path=/Networking~#v0.9.0"
}
```

For a local checkout at `Packages/com.kekchpek.dragon-data`, Unity loads the core package from that directory. Use a local dependency for networking.

```json
{
  "com.kekchpek.dragon-data.networking": "file:com.kekchpek.dragon-data/Networking~"
}
```

### Install the Dragon Data Networking skill

The Unity editor offers to copy the networking skill into `.agents/skills/dragondata-networking/SKILL.md` in the project root. It offers an update when the installed file differs from the packaged template. Unity checks when the editor opens, when the networking package is installed or updated, and when it imports the template. **Install** copies the template and **Update** replaces the existing file. **Close** dismisses the prompt for this template during the current editor session. **Don't Ask Again** suppresses prompts for this template in the current project.

To install or refresh manually, copy `SKILL_TEMPLATE.md` from the networking package root (`Networking~/SKILL_TEMPLATE.md` in the repository) to `.agents/skills/dragondata-networking/SKILL.md`.

## Changes in 0.4.0

- `Flush()` sends the ordered direct or batched edits of each server-authoritative list. Each replication peer consumes its own pending operations.
- An insertion followed by removal of exactly the same range cancels out. Failed frame encoding keeps pending operations available for retry.
- Frames with multiple operations on the same list require Networking 0.4.0 on both peers. [Server-authoritative lists and remote commands](#server-authoritative-lists-and-remote-commands)

## Changes in 0.3.0

- Register server-authoritative unmanaged or string lists to send changed ranges between snapshots. Clients can read and observe these lists, and only the server can update them.
- Use `ExecuteRemoteCommand` to send a command for execution on the server without a client handler or prediction.

[Server-authoritative lists and remote commands](#server-authoritative-lists-and-remote-commands)

## Changes in 0.2.0

- Run registered commands through `ExecuteCommand` on the client and host. Remote commands still enter the server through `Receive`.
- Send latest values from client to server over an unreliable channel. Each field tracks freshness independently, and periodic refreshes repeat unchanged values.
- The built-in TCP API and the `Predict` method have been removed. See [migration instructions](#migrate-an-existing-integration) for connection setup and the command API.

## Set up a scope for explicit prediction

Create one `ReplicationScope` at each end of a session. Register the same numeric field IDs, types, codecs and list modes on each end before starting the server or client. A scope owns its registered entries for the lifetime of the session. Write reliable fields through `ReplicationPatch`. Use the returned handles for UI bindings and reads. Other entries in the environment can use the regular DragonData APIs.

Register each command ID with `RegisterCommand(commandId, handler)` on the client and the server. Each handler receives the payload and returns a patch for its own scope or `null`. `client.ExecuteCommand(commandId, payload, nowSeconds)` runs the client handler, applies its patch locally, hands the numbered input to the transport callback, and returns its sequence number. A client handler can return `null` to submit the command without a local change. `server.Receive(input)` checks the sequence and runs the registered server handler against authoritative data.

This example runs both ends in one process. The queue represents the client transport. Command `1` requests a value from `0` to `100` using a four-byte little-endian payload.

```csharp
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Kekchpek.DragonData;
using Kekchpek.DragonData.Networking;

const ushort X = 1;
const ushort SetX = 1;
var codec = new ReplicationCodec<int>((writer, value) => writer.Write(value), reader => reader.ReadInt32());

var authoritative = new ReplicationScope(new DragonDataEnvironment());
var clientView = new ReplicationScope(new DragonDataEnvironment());
authoritative.RegisterValue(X, "State", "X", codec, 10);
var visibleX = clientView.RegisterValue(X, "State", "X", codec);

ReplicationPatch BuildSetX(ReplicationScope scope, ReadOnlyMemory<byte> payload)
{
    if (payload.Length != sizeof(int))
        return null;

    var value = BinaryPrimitives.ReadInt32LittleEndian(payload.Span);
    return value >= 0 && value <= 100 ? scope.CreatePatch().Set(X, value) : null;
}

var server = new ReplicationServer(authoritative);
server.RegisterCommand(SetX, payload => BuildSetX(authoritative, payload));

var outgoing = new Queue<byte[]>();
var client = new ReplicationClient(clientView, input =>
{
    outgoing.Enqueue(ReplicationWire.Encode(input));
    return true;
});
client.RegisterCommand(SetX, payload => BuildSetX(clientView, payload));

client.Apply(ReplicationWire.DecodeState(ReplicationWire.Encode(server.Snapshot())));

var commandPayload = new byte[sizeof(int)];
BinaryPrimitives.WriteInt32LittleEndian(commandPayload, 12);
client.ExecuteCommand(SetX, commandPayload, nowSeconds: 0);
// visibleX.Value is 12 before the server receives the command.
server.Receive(ReplicationWire.DecodeInput(outgoing.Dequeue()));

var update = server.Flush();
if (update != null)
    client.Apply(ReplicationWire.DecodeState(ReplicationWire.Encode(update)));

// Host input uses the same server handler. The guest's ProcessedThrough stays at 1.
BinaryPrimitives.WriteInt32LittleEndian(commandPayload, 20);
server.ExecuteCommand(SetX, commandPayload);
var hostUpdate = server.Flush();
if (hostUpdate != null)
    client.Apply(ReplicationWire.DecodeState(ReplicationWire.Encode(hostUpdate)));
```

Use `Expect` and `ExpectList` to record the assumptions of a forecast, including values read by the game operation. If any assumption fails during reconciliation, the entire patch stays out of the visible state until it can be applied or the server processes its input. Use `SetList<T>` to replace a list and `Set` to write a scalar in the same patch.

For host input, `server.ExecuteCommand(commandId, payload)` returns `true` when the handler returns a patch and all its conditions hold. `Flush()` includes resulting changes in the normal state stream with the guest's current `ProcessedThrough`. Use `server.Commit(patch)` for authoritative changes outside of commands. The constructor overload `new ReplicationServer(scope, handler)` remains available for existing code. Its handler is the fallback for incoming commands without a registered handler.

## Server-authoritative lists and remote commands

Use `RegisterAuthoritativeList<T>` with matching field IDs and codecs on both peers. Use separate environments for the server and client when they run in the same process. On the server, edit the returned list directly or through `batch.Edit(list)`. On the client, the `ReplicationClient` constructor protects the returned list against local writes, including writes through another handle to the same entry. Direct mutation attempts log an error and leave the list untouched. `PopBack` and `batch.Edit(list)` also throw `InvalidOperationException`. `Bind` and the filtered `BindAdded`, `BindRemoved` and `BindReplaced` subscriptions receive the operations applied by the server update. If a local command handler returns a prediction that writes an authoritative list, the client logs the error, skips the entire local patch and still sends the command.

After installing the initial snapshot, call `client.ExecuteRemoteCommand(commandId, payload)` to send an input for server execution. Register its handler on the server. It can edit the authoritative list through the handle or return a `SetList` patch to replace its contents. When returning a patch with guards or other writes, use the patch for list replacement as well to apply them together. Remote commands share the reliable input sequence and `TryFlushCommand()` retry behavior with `ExecuteCommand`.

```csharp
const ushort Inventory = 2;
const ushort ClearInventory = 3;
var codec = new ReplicationCodec<int>((writer, item) => writer.Write(item), reader => reader.ReadInt32());

var serverInventory = serverScope.RegisterAuthoritativeList(Inventory, "Player", "Inventory", codec);
var inventory = clientScope.RegisterAuthoritativeList(Inventory, "Player", "Inventory", codec);

var server = new ReplicationServer(serverScope);
server.RegisterCommand(ClearInventory, payload =>
{
    if (!payload.IsEmpty)
        return null;
    serverInventory.Clear();
    return serverScope.CreatePatch();
});
var client = new ReplicationClient(clientScope, trySendCommand);

// After delivering server.Snapshot() and applying it on the client.
client.ExecuteRemoteCommand(ClearInventory, ReadOnlyMemory<byte>.Empty);
// The list updates when the client applies the server's next state frame.
```

After the server starts, each peer accumulates its own journal of committed operations on an authoritative list. `Flush()` sends those operations in order. An index refers to the state after the preceding operations. Removing the first item and appending another sends two operations and the appended value. An insertion followed immediately by a removal of exactly the same range cancels out. `SetList` derives one changed range from the replacement contents. Use individual list operations to preserve separate edits in the journal.

A successful frame consumes the operations it covers. If encoding fails, fix the cause and retry `Flush()`. A whole-list reset or a journal that exceeds 256 operations or 4 MiB of retained data can send a full list replacement. Initial and resync snapshots carry complete contents. Update both peers before using frames with multiple operations for the same list.

For strings, use `RegisterAuthoritativeStringList` with the same field ID on both peers. It returns a `BindableStringList` and supplies the UTF-8 codec. Use `SetStringList` in the server patch. For example, register `scope.RegisterAuthoritativeStringList(Names, "Lobby", "Names")` on each peer and write `serverScope.CreatePatch().SetStringList(Names, updatedNames)` on the server. `null`, empty strings and Unicode are supported. Each string may occupy up to 1 MiB in UTF-8. The state payload, decoded size and configured element limit still apply. The client acquires the list with `GetStringList` or keeps the handle from registration, and can send changes through `ExecuteRemoteCommand`.

## Migrate an existing integration

If you previously used `DragonDataNetwork.StartServer` and `ConnectAsync`, move connection setup and message delivery into your application's transport. Register the fields to replicate in both scopes and use `ExecuteCommand` to send registered commands. Install the initial state from `server.Snapshot()` with `client.Apply()`, then deliver subsequent frames in order.

To migrate from the former `Predict` API, move patch construction from each call site into its registered command handler and pass the existing send operation to the `ReplicationClient` constructor.

For in-memory snapshots of whole containers, use the [core DragonData snapshot APIs](../README.md#in-memory-container-snapshots).

## Journal and timeout

- The client merges consecutive unconditional assignments to the same scalar into one prediction. Each input still goes to the server. Patches with dependencies, list replacements or multiple fields retain their transaction boundaries.
- `ProcessedThrough` covers the guest commands that the server finished processing at that state revision. A valid input sequence advances it even when the command is unregistered, returns `null`, or fails a patch condition. The client retires covered predictions and applies the reconciled view in one DragonData batch.
- Call `TryRequestResync(nowSeconds, out request)` on the environment thread using monotonic seconds from the same clock as `ExecuteCommand`. Send a returned request to `server.Resync` and apply its response. A resync can be requested immediately on a missing base. An overdue prediction requests a snapshot after the configured timeout, and retries are spaced by that timeout. The response carries the actual server cutoff, so newer predictions can remain pending.
- The default prediction journal is capped at 256 groups and 4 MiB of raw value and list payloads, including expectations. If a new prediction would exceed either budget, `ExecuteCommand` throws before consuming an input number or changing visible state.

## Transport and scope limits for explicit prediction

Run the session on the DragonData environment thread. The transport callback must queue commands for reliable ordered delivery and return `true` when it accepts the input. Avoid calling back into the client from this callback. If it returns `false`, the client keeps that input and any local prediction. Call `TryFlushCommand()` from the transport pump to retry the same input. Both client command methods try to send the pending input first and throw `InvalidOperationException` if the transport still cannot accept it.

Retain the server output from `Snapshot`, `Resync` and `Flush` until the transport accepts it. Send every server frame on the same response stream in generation order. A snapshot supersedes pending server changes and establishes the base for future deltas. Create fresh scopes and install a new snapshot when restarting the session.

This version uses one fixed scope per client/server pair. Use distinct scopes for unrelated data and keep data that must change atomically on one stream. State messages are limited to 4 MiB and each registered list has a configurable element limit. `RegisterList` encodes a changed list as a complete replacement. `RegisterAuthoritativeList` can reduce bandwidth for sparse updates. Client application still has to shift or copy elements when indices change. Validate and authorize commands in the game's server handler.

## Latest values from client to server

Use `RegisterLatestValue<T>` before constructing the endpoints. Register matching field IDs and codecs on both ends. Each sample carries the entire `unmanaged` value. The server scope for a guest session determines which fields that guest can update. An optional server-side `validator` can reject an individual sample while keeping the field's last accepted sequence.

In this example, the client writes a position coordinate and the application delivers the encoded frame as a datagram. Group related coordinates or pose components in one struct to send them as one sample.

```csharp
using Kekchpek.DragonData;
using Kekchpek.DragonData.Networking;

const ushort PositionX = 7;
var codec = new ReplicationCodec<float>((writer, value) => writer.Write(value), reader => reader.ReadSingle());

var serverScope = new ReplicationScope(new DragonDataEnvironment());
var receivedX = serverScope.RegisterLatestValue(PositionX, "Player", "PositionX", codec,
    validator: value => !float.IsNaN(value) && !float.IsInfinity(value));
var server = new ReplicationServer(serverScope);

var clientScope = new ReplicationScope(new DragonDataEnvironment());
var localX = clientScope.RegisterLatestValue(PositionX, "Player", "PositionX", codec);
var client = new ReplicationClient(clientScope, _ => false); // Only latest frames are sent in this example.

localX.Value = 3.5f;
var frame = client.FlushLatest(nowSeconds: 0);
if (frame != null)
{
    var datagram = ReplicationWire.Encode(frame);
    server.ReceiveLatest(ReplicationWire.DecodeLatest(datagram));
}
// receivedX.Value is 3.5f after the datagram is accepted.
```

Call `FlushLatest(nowSeconds)` from the application's send loop using the same monotonic clock as `ExecuteCommand` and `TryRequestResync`. The first flush includes all latest fields. Between full refreshes, the client sends changed fields and returns `null` when it has nothing to send. Periodic full refreshes repeat the current values even if they have stopped changing. The client constructor's `latestRefreshInterval` defaults to 250 ms.

The server compares sequences per field and accepts newer samples independently, even across gaps or out-of-order datagrams. `ReceiveLatest` applies accepted values in one batch and returns `true` when at least one field was accepted. This client-to-server path can start before the first reliable snapshot. Latest fields travel only in `LatestFrame`, with sequences independent of the reliable command stream. The game controls any forwarding and presentation of the received values.

Sequence tracking belongs to the dedicated server scope for the guest session. On reconnect, create fresh client and server instances with fresh scopes, and route datagrams from the active session to its own server instance.

A full refresh puts every latest field in one frame. Size the registered values for the transport's message limit, or fragment and reassemble the frame in the transport.
