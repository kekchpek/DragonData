# DragonData Networking

DragonData Networking synchronizes named DragonData containers over TCP. It also exposes a lower-level replication API for guarded client predictions.

## Install

DragonData Networking 0.1.1 requires Unity 6.2 or later. To install it with DragonData 0.6.2 from Git, add both entries to `dependencies` in `Packages/manifest.json`.

```json
{
  "com.kekchpek.dragon-data": "https://github.com/kekchpek/DragonData.git#v0.6.2",
  "com.kekchpek.dragon-data.networking": "https://github.com/kekchpek/DragonData.git?path=/Networking~#v0.6.1"
}
```

### Install the Dragon Data Networking skill

The Unity editor offers to copy the networking skill into `.agents/skills/dragondata-networking/SKILL.md` in the project root. It checks when Unity opens and when the networking package is installed or updated. **Install** copies the template and replaces the file when updating an existing skill. **Close** dismisses the prompt for the current editor session. **Don't Ask Again** suppresses this prompt until the networking package version changes.

To install or refresh manually, copy `SKILL_TEMPLATE.md` from the networking package root (`Networking~/SKILL_TEMPLATE.md` in the repository) to `.agents/skills/dragondata-networking/SKILL.md`.

## Start a server or client

Use the static `DragonData` API for game state and bindings. Select entire named containers at startup. The server and client each use the shared DragonData environment of their own process.

```csharp
using Kekchpek.DragonData;
using Kekchpek.DragonData.Networking;

// In the server process
var score = DragonData.GetValue<int>("World", "Score", 10);
var server = DragonDataNetwork.StartServer(7777, "World", "Players");
score.Value += 5;
```

```csharp
// In the client process
var score = DragonData.GetValue<int>("World", "Score");
var client = await DragonDataNetwork.ConnectAsync("192.168.1.50", 7777, "World", "Players");
// Existing handles see the initial snapshot when ConnectAsync completes.
```

`StartServer(port, containers)` listens on all IPv4 interfaces. Use the `IPAddress` overload to bind a specific interface, or port `0` to choose an available port and read `server.Port`. A client can request a subset of the server's containers. A connection that requests an unavailable container fails before applying any state. Use one role per process and dispose the returned session to stop it. In play mode a persistent Unity component pumps the transport automatically. Outside play mode use `Connect(...)`, call `Pump()` on the environment thread, and wait for `client.Ready`.

Ordinary server writes, new entries, deletions, list changes, and batches advance the named container's revision. The server sends an initial snapshot and then snapshots of the containers whose revisions changed. A client's existing `Mutable<T>` and `BindableList<T>` handles retain their identity. A changed list publishes `Reset` through `Bind`. Client snapshots are applied together before bindings run.

Use `client.TrySendCommand(commandId, payload, out sequence)` for gameplay commands. `server.CommandReceived` receives the connection ID and command on the environment thread. Validate the command and use the ordinary DragonData API to change authoritative data. `client.ProcessedThrough` tracks completed commands. Direct client writes are local and may be replaced by a later server snapshot. The lower-level prediction API below supports guarded optimistic patches.

The container API supports unmanaged values and lists. Use compatible game builds and type layouts on both ends. In IL2CPP, ensure each replicated value or list type is used through the corresponding typed DragonData API before receiving it, so its storage type is available. The runtime limit is 4 MiB per container snapshot and 32 MiB per TCP frame. A change to one value sends the full changed container, so container size determines bandwidth. Connection authentication and encryption belong to the application's transport deployment.

## Set up a scope for explicit prediction

Create one `ReplicationScope` for each end of an ordered replication stream. Register the same numeric field IDs, types and codecs on each end. A scope owns its registered entries for the lifetime of the session. Initialize them before starting the server or client, then route changes to them through `ReplicationPatch`. Ordinary `Mutable` and `BindableList` handles remain available for UI bindings and reads. Other entries in the environment can use the regular DragonData APIs.

This example runs both ends in one process. The `Receive` and `Apply` calls show where a transport delivers the encoded messages. Here, command `1` requests a value from `0` to `100` using a four-byte little-endian payload.

```csharp
using System;
using System.Buffers.Binary;
using Kekchpek.DragonData;
using Kekchpek.DragonData.Networking;

const ushort X = 1;
const ushort SetX = 1;
var codec = new ReplicationCodec<int>((writer, value) => writer.Write(value), reader => reader.ReadInt32());

var authoritative = new ReplicationScope(new DragonDataEnvironment());
var clientView = new ReplicationScope(new DragonDataEnvironment());
authoritative.RegisterValue(X, "State", "X", codec, 10);
var visibleX = clientView.RegisterValue(X, "State", "X", codec);

var server = new ReplicationServer(authoritative, input =>
{
    if (input.CommandId != SetX || input.Payload.Length != sizeof(int))
        return null;

    var value = BinaryPrimitives.ReadInt32LittleEndian(input.Payload.Span);
    return value >= 0 && value <= 100 ? authoritative.CreatePatch().Set(X, value) : null;
});
var client = new ReplicationClient(clientView, TimeSpan.FromSeconds(5));

client.Apply(ReplicationWire.DecodeState(ReplicationWire.Encode(server.Snapshot())));

var payload = new byte[sizeof(int)];
BinaryPrimitives.WriteInt32LittleEndian(payload, 12);
var input = client.Predict(SetX, payload, clientView.CreatePatch().Set(X, 12), nowSeconds: 0);
server.Receive(ReplicationWire.DecodeInput(ReplicationWire.Encode(input)));

var update = server.Flush();
if (update != null)
    client.Apply(ReplicationWire.DecodeState(ReplicationWire.Encode(update)));
```

Use `Expect` and `ExpectList` to record the assumptions of a forecast, including values read by the game operation. If any assumption fails during reconciliation, the entire patch stays out of the visible state until it can be applied or the server processes its input. Use `SetList<T>` to replace a list and `Set` to write a scalar in the same patch. Use `server.Commit(patch)` for authoritative changes that originate on the server.

## Journal and timeout

- The client merges consecutive unconditional assignments to the same scalar into one prediction. Each input still goes to the server. Patches with dependencies, list replacements or multiple fields retain their transaction boundaries.
- `ProcessedThrough` covers all commands that the server finished processing at that state revision. An input may advance it without changing a field. The client retires covered predictions and applies the reconciled view in one DragonData batch.
- Call `TryRequestResync(nowSeconds, out request)` on the environment thread using monotonic seconds from the same clock as `Predict`. Send a returned request to `server.Resync` and apply its response. A resync can be requested immediately on a missing base. An overdue prediction requests a snapshot after the configured timeout, and retries are spaced by that timeout. The response carries the actual server cutoff, so newer predictions can remain pending.
- The default prediction journal is capped at 256 groups and 4 MiB of raw value and list payloads, including expectations. If a new prediction would exceed either budget, `Predict` throws before allocating an input number or changing visible state. The caller can wait for progress or pass a null prediction to submit just the input.

## Transport and scope limits for explicit prediction

Run the session on the DragonData environment thread. Supply a reliable ordered message transport. Retain the output from `Predict`, `Snapshot`, `Resync` and `Flush` until your transport has accepted it. Send every server frame on the same response stream in generation order. A snapshot supersedes pending server changes and establishes the base for future deltas. Create fresh scopes and install a new snapshot when restarting the session.

This version uses one fixed scope per client/server pair. Use distinct scopes for unrelated data and keep data that must change atomically on one stream. State messages are limited to 4 MiB and each registered list has a configurable element limit. A changed list is encoded as a complete replacement, so its work and bandwidth scale with its length. Large-world use needs transport framing or fragmentation, spatial subscriptions and incremental changes for large lists. Validate and authorize commands in the game's server handler.
