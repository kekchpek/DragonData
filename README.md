# DragonData

DragonData stores application data in named Unity containers and provides typed handles for reading, writing, and observing values. Each entry is identified by its container name, value type, and data name. Containers also hold named `BindableList<T>` and `BindableStringList` collections.

## Install

DragonData requires Unity 6.2 or later. Run this command from your Unity project folder using the OpenUPM CLI. [OpenUPM CLI setup](https://openupm.com/docs/getting-started-cli.html)

```sh
openupm add com.kekchpek.dragon-data
```

You can also open **Window → Package Manager** in Unity, select **+ → Install package from git URL**, and enter `https://github.com/kekchpek/DragonData.git#v0.9.0`.

For client/server replication over your application's transport, see the [DragonData Networking installation instructions](Networking~/README.md#install).

### Install the Dragon Data skill

The Unity editor offers to install the Dragon Data skill to `.agents/skills/dragondata/SKILL.md` in the project root. It offers an update when the installed file differs from the packaged template, even by one character. Unity checks when the editor opens, when the package is installed or updated, and when it imports the template.

- **Install** copies the packaged skill into the project. **Update** replaces the existing `SKILL.md` with the packaged copy.
- **Close** dismisses the prompt for this template during the current editor session.
- **Don't Ask Again** suppresses prompts for this template in the current project. Changes to the packaged template can trigger a new prompt.

To install or refresh the skill manually, copy the core package's `SKILL_TEMPLATE.md` to `.agents/skills/dragondata/SKILL.md` in the project root.

Unity offers a separate skill for the installed networking package. [Install the Dragon Data Networking skill](Networking~/README.md#install-the-dragon-data-networking-skill)

## Changes in 0.9.0

- Server-authoritative `BindableList<T>` and `BindableStringList` accumulate committed edits for each replication peer. [Networking 0.4.0](Networking~/README.md#changes-in-040)

## Changes in 0.8.0

- Use `BindableStringList` for observable lists of strings in write batches, save slots and container snapshots. Saves that contain string lists require 0.8.0 or later. [String lists](#string-lists)
- Networking adds server-authoritative list deltas and remote commands that run on the server. [Networking 0.3.0](Networking~/README.md#changes-in-030)

## Changes in 0.7.0

- The Unity editor compares each installed skill with its packaged template byte for byte and offers an update when the contents differ.
- The networking package moves to registered commands and explicit client/server replication over the application's transport. It adds latest-value updates from client to server and removes the built-in TCP API. [Networking 0.2.0](Networking~/README.md#changes-in-020)

## Changes in 0.6.2

- Reused `Bindable<T>` and `Mutable<T>` handles read stored values through a cached array index. The first read after a storage layout change refreshes the index.

## Changes in 0.6.1

- Install the Dragon Data and Dragon Data Networking skills separately in each Unity project. The networking skill includes a pattern for synchronizing game entities by ID.

## Changes in 0.6.0

- Synchronize Unity `Transform` and `Rigidbody` values in both directions. Each GameObject shares one synchronizer, and pending DragonData changes take priority over scene changes. [Bind Unity transforms and rigidbodies](#bind-unity-transforms-and-rigidbodies)

## Changes in 0.5.0

- Commit scalar updates and list edits together with `BeginBatch()`.
- Use `BindableList<T>` for list subscriptions and range updates. See [migration from HyperList](#migrating-from-hyperlistt) for replacements for writable buffer access. Existing save files use the same format.
- Capture and apply named-container snapshots in memory.
- The Unity editor can install or update the bundled DragonData skill.

## Changes in 0.4.0

- Use `GetReferenceValue<T>` for class bindings. Replace `GetValue<T>` calls that use reference types when upgrading from 0.3.0.
- The compiler checks that a class stored in a named container implements `ISaveableObject` and has a public parameterless constructor. Saves from 0.3.0 work with the new API.

## Changes in 0.3.0

- Bindings support reference types. Named save containers accept classes that implement `ISaveableObject`.
- Saves containing object entries require DragonData 0.3.0 or later. This version reads saves written by DragonData 0.1.0 and 0.2.0.

## Changes in 0.2.0

- `GetValue<T>` creates missing entries immediately. Use `TryGetValue<T>` to read an existing entry and `RemoveValue<T>` to delete one.
- `GetValue<T>` without a container name creates a runtime-only value in `__NO_SAVE_CONTAINER__`.
- `GetList<T>` adds named `HyperList<T>` collections. Container loads restore saved lists automatically, and individual lists can be saved to and loaded from streams.

The package reads the scalar-only save format from 0.1.0. Container saves that include lists require DragonData 0.2.0 or later.

## Read, write, and observe

`GetValue<T>` accepts `unmanaged` types, and `GetReferenceValue<T>` accepts reference types. Both return a `Mutable<T>` and immediately create a missing entry with the supplied default. Omitting the default uses `default(T)`. Calls for an existing key return a handle to its current value. Handles to the same entry share its value, and a mutable handle converts implicitly to a read-only `Bindable<T>`. Saving a persistent container includes newly created entries with their initial values.

```csharp
using Kekchpek.DragonData;
using UnityEngine;

DragonData.Load("Player", "default");
var coins = DragonData.GetValue<int>("Player", "Coins", 10);

Bindable<int> display = coins;
ChangeHandler<int> render = count => Debug.Log(count);
display.Bind(render);

coins.Value += 5;
DragonData.Save("Player");

display.Unbind(render);
```

Use `Bind` and `Unbind` with an `Action`, a `ChangeHandler<T>` or `Action<T>`, an `Action<T, T>` receiving the previous and current values, or a `RefChangeHandler<T>` receiving the current value as `in T`. The previous/current overload starts with the next change. The other overloads call immediately by default and accept `callImmediately: false`. Keep the handler so you can remove it during teardown. `OnAnySubscription` and `OnSubscriptionsCleared` on a mutable handle observe subscription changes.

`Value` and `Set` notify when the value compares unequal. Use `ForceSet` to publish even when the value compares equal. `Proxy(source)` copies and follows a source until an explicit assignment or `StopProxying()`.

## Bind Unity transforms and rigidbodies

Use `GetTransformBinding(containerName, dataName)` or `GetRigidbodyBinding(containerName, dataName)` to synchronize a scene object with a named DragonData entry. Omit `containerName` for a runtime-only entry. Both methods are available on `DragonData` and `DragonDataEnvironment` and use the same keys as `GetValue<TransformData>` and `GetValue<RigidbodyData>`. Supply a `TransformData` or `RigidbodyData` initial value to create a missing entry immediately. Without an initial value the getter registers the type and leaves a missing entry absent, so you can get the binding before `Load` and bind the scene object afterwards.

```csharp
using Kekchpek.DragonData;

var pose = DragonData.GetTransformBinding("World", "DoorPose");
DragonData.Load("World", "default");
pose.Bind(doorTransform);

var body = DragonData.GetRigidbodyBinding("BallPhysics");
body.Bind(ballRigidbody);

// Later, disconnect each binding by its entry and target.
pose.Unbind(doorTransform);
body.Unbind(ballRigidbody);
```

Call `Bind` and `Unbind` on Unity's main thread. `Bind` adds or reuses the GameObject's `DragonDataSynchronizer` component. A GameObject shares one synchronizer across its Transform and Rigidbody bindings. Repeated `Bind` calls for the same entry and target keep a single binding. Call `Unbind(target)` on that entry to disconnect it. Destroying the synchronizer or GameObject releases all of its bindings.

When migrating code that kept a `Bind` result, keep the binding and target for the later `binding.Unbind(target)` call.

After its last binding ends, the synchronizer removes itself immediately in Edit Mode. In Play Mode it schedules removal in its next active `LateUpdate`.

If the entry is missing, `Bind` initializes it from the target. An open write batch defers initialization and synchronization in its environment until the batch closes. In `LateUpdate`, an existing or newly loaded value takes priority over changes to the target. When there is no pending DragonData change, the synchronizer publishes any changes from the target. Removing a bound entry suspends its synchronization until the entry is restored. Disabling the synchronizer or GameObject also pauses synchronization. The stored value takes priority after either restoration or reactivation.

Use `binding.Value` to read or replace stored state. A missing entry reads as `TransformData.Identity` or `RigidbodyData.Default`.

`TransformData.Capture(transform)` reads `LocalPosition`, `LocalRotation`, and `LocalScale`. Restore the intended hierarchy before applying saved local coordinates.

`RigidbodyData.Capture(rigidbody)` reads world position and rotation, linear and angular velocity, mass, damping, velocity limits, sleep threshold, solver iterations, gravity, and kinematic mode. Velocity writes apply to dynamic bodies. A single capture has zero acceleration. During synchronization, the read-only `Acceleration` and `AngularAcceleration` estimate changes in velocity per second. The component uses elapsed fixed time in `SimulationMode.FixedUpdate` and elapsed game time in the other simulation modes. If you bind both components on the same GameObject, their entries both control position and rotation and should agree on the pose.

## Write batches

Use `BeginBatch()` on `DragonData` or a `DragonDataEnvironment` to update several existing values together. The same `Mutable<T>` handles work for immediate writes and batch writes.

```csharp
var x = DragonData.GetValue<int>("X");
var y = DragonData.GetValue<int>("Y");

x.Value = 10;

using var batch = DragonData.BeginBatch();
batch.Set(x, 20);
batch.Set(y, batch.Get(x) + 10);
batch.Commit();
```

`batch.Set` stages a replacement. `batch.Get` reads the staged value when present. Ordinary reads see committed values. `Commit` validates the targets, applies all writes, and closes the batch before notifying subscribers. Repeated writes to a key produce at most one notification from its previous value to its final value. A validation failure or disposal before commit discards the batch. Exceptions from subscribers occur after the writes are committed.

Use `Commit(onApplied)` when an integration must update its bookkeeping after the batch closes and before `Bind` callbacks run. The callback runs for a successful empty batch as well. If it throws, the data has already been committed and the notification sequence stops. Use a short callback that can complete without throwing.

Each environment can have one active batch. Another `BeginBatch()` on that environment logs an error and throws `InvalidOperationException`. While the batch is open, direct writes, proxy changes, removals, loads and named-list mutations in that environment log an error and are skipped. A rejected operation throws `InvalidOperationException` if it must return a newly created handle or a popped list element. Existing handles and read-only list access remain available. Other environments and standalone lists can still be written.

Stage replacements for existing values from the same environment. Stop an active proxy before batching a write to its target. For references, stage a replacement object with `batch.Set`. Writes to an object's fields bypass DragonData. Use the batch on the environment's owning thread.

## In-memory container snapshots

The core DragonData package provides these APIs for capturing and applying state in memory.

Use `DragonData.SharedEnvironment` to access the environment used by the static facade. `GetContainerRevision(name)` detects changes to a named container without enumerating its contents. `CaptureContainer(name)` creates an in-memory snapshot of its unmanaged values, unmanaged lists and string lists. An absent container produces an empty snapshot. The default limit is 4 MiB. Keep snapshot producers and consumers on compatible type layouts.

`ApplyContainerSnapshots(snapshots)` validates all snapshots before replacing any entries. Existing handles and list instances keep their identity. Subscribers run after all replacements, and changed lists publish `Reset`. Use the `onApplied` overload to update integration state before notifications. These methods use the environment thread and preserve active save slots. Use the persistence API for `ISaveableObject` values.

## Runtime-only values

Use `GetValue<T>(dataName)` for `unmanaged` types or `GetReferenceValue<T>(dataName)` for reference types, with an optional initial value. Both methods use the reserved container `__NO_SAVE_CONTAINER__`. Calls for the same type and data name share an entry within the environment.

```csharp
var selectedSlot = DragonData.GetValue<int>("SelectedSlot", -1);
Bindable<int> selection = selectedSlot;
selectedSlot.Value = 2;

var windowTitle = DragonData.GetReferenceValue<string>("WindowTitle", "Shop");
```

`Save`, `SaveAll` and `Load` skip the reserved container and never access disk for it. To check or remove a runtime-only entry, pass `__NO_SAVE_CONTAINER__` to `TryGetValue<T>` or `RemoveValue<T>`.

## Save class instances

Call `GetReferenceValue<T>(containerName, dataName)` with a concrete class that implements `ISaveableObject` and has a public parameterless constructor. Specify the type argument when omitting the initial value. Each non-null value must be an instance of the declared type `T`. DragonData supports `null`, including as the initial value when you omit the default.

```csharp
using System.IO;
using Kekchpek.DragonData;

var progress = DragonData.GetReferenceValue<PlayerProgress>("Player", "Progress");
DragonData.Load("Player", "default");
progress.Value ??= new PlayerProgress();
progress.Value.Level++;
DragonData.Save("Player");

public sealed class PlayerProgress : ISaveableObject
{
    public int Level;

    public void Save(BinaryWriter writer) => writer.Write(Level);
    public void Load(BinaryReader reader) => Level = reader.ReadInt32();
}
```

`Save` reads each object's current state. To notify bindings after changing an object's fields, call `ForceSet` with that object. The class defines its own binary layout and can write a version field to support schema changes. Read the entire record in `Load`. Use the supplied reader or writer only during the call and leave it open.

A successful `Load` creates fresh non-null instances and makes them available through existing handles. Read the handle again after loading to get the new instance. On IL2CPP, call `GetReferenceValue<T>` in a named container for each persisted class before loading. The `new()` constraint lets Unity preserve the parameterless constructor when it is used only during loading.

## Check or remove an entry

Use `TryGetValue<T>(containerName, dataName, out value)` to read an existing entry and get `false` when the key is absent. `RemoveValue<T>(containerName, dataName)` removes the entry from memory and returns `true` on removal or `false` for an absent key. Both methods are available on `DragonData` and `DragonDataEnvironment`. For a persistent container, call `Save(containerName)` to record the deletion in the active slot.

```csharp
if (DragonData.RemoveValue<int>("Player", "Coins"))
    DragonData.Save("Player");
```

Removal detaches the proxy targeting the removed key, if present. For change handlers, removal is silent. These handlers are associated with the key and receive notifications on subsequent value changes after the key is recreated. A handle whose key is missing after removal or load reads its own default. Assigning `Value`, calling `Set` or `ForceSet`, and starting `Proxy` require an existing entry and throw `InvalidOperationException` while the key is absent. Call `GetValue<T>` or `GetReferenceValue<T>` again to recreate it and resume writing through existing handles.

## Lists

`DragonData.GetList<T>(containerName, listName)` and the matching `DragonDataEnvironment` method return a shared `BindableList<T>` with `unmanaged` elements. The container, element type and list name identify the list. Lists and scalar values have independent keys. A new list is empty. Saving a persistent container includes each list's elements in order. Use `new BindableList<T>()` for a standalone observable list.

```csharp
DragonData.Load("Player", "default");
var inventory = DragonData.GetList<int>("Player", "Inventory");
inventory.Add(42);
DragonData.Save("Player");
```

`Bind` receives an ordered span of `BindableListChange<T>` records. `BindAdded`, `BindRemoved`, and `BindReplaced` receive individual matching records. Unsubscribe with the corresponding `Unbind` method and the same handler. Subscriptions start with the next change. Read the current list for initial contents.

A record carries its operation kind, index, and affected old or new values. The `OldItems` and `NewItems` spans describe that operation. `Clear` reports a single range removal. `SwapAndRemoveAt` reports a removal with `MovedFrom` and `MovedItem` when it fills the gap from the tail. Each assignment through the indexer reports a replacement. A full replacement via `TakeCopyFrom` or `Load` reports `Reset`. If a group contains `Reset`, rebuild your view from the committed list. That state includes the whole group.

Use `batch.Edit(list)` to stage list operations in the list's environment. The editor's indices and count include earlier staged operations. An indexed read can scan earlier operations to resolve the element. The original list shows committed values. `Commit()` applies every list and scalar write before publishing one group of changes per edited list. The indices in this group are interpreted in operation order. A handler that reads the list sees the committed state. An editor remains valid until its batch closes.

```csharp
var values = DragonData.GetList<int>("World", "Values");
var revision = DragonData.GetValue<int>("World", "Revision");

using var batch = DragonData.BeginBatch();
var edit = batch.Edit(values);
edit.Add(20);
edit[edit.Count - 1] = 30;
batch.Set(revision, batch.Get(revision) + 1);
batch.Commit();
```

When a DragonData Networking client takes ownership of a [server-authoritative list](Networking~/README.md), the list becomes read-only to application code through all handles in that environment. Attempted direct writes log an error and are skipped. `PopBack()` and `batch.Edit(list)` also throw `InvalidOperationException`. Loading a save or applying a container snapshot skips protected lists and logs any attempted replacement with different contents. Receive list updates and request changes through the replication session.

### Migrating from `HyperList<T>`

Replace the type name with `BindableList<T>`. `GetList<T>` keeps the same name and arguments. Read through the indexer, `GetReadOnlySpan()`, or `CopyTo()`. Use the indexer or `SetRange()` for writes that previously used `GetRef()`, `GetSpan()`, or `Buffer`. The array constructor copies its input. Obtain a fresh read-only span after changing or loading the list. Existing saves and individual list streams use the same binary format.

`Load` creates any saved lists that are missing from the container, including lists with new names or element types. Call `GetList<T>` afterward to retrieve the loaded contents. Existing list instances keep their subscriptions and receive a reset after the container is fully loaded. A list absent from the slot is emptied.

Mono can resolve saved element types dynamically. On AOT builds, call `GetList<T>` once for each persisted element type in the same environment before loading. That registration covers every list name and container for that type in the environment.

Call `list.Save(stream)` and `list.Load(stream)` to write and read an individual list from the stream's current position. Both methods leave the stream open. `Load` validates the element type, layout and byte order before replacing the contents and publishing a reset. Container saves with lists require a DragonData version that supports lists, and current DragonData can read earlier container saves.

### String lists

Get a shared `BindableStringList` through `DragonData.GetStringList(containerName, listName)` or the equivalent environment method. Use `new BindableStringList()` for a standalone list. The string list supports the same list operations, `Bind`, the operation-specific bindings and `batch.Edit(list)`. Strings are immutable and can be replaced through the indexer.

```csharp
var names = DragonData.GetStringList("Lobby", "Names");
names.Add("Мария");
using (var batch = DragonData.BeginBatch())
{
    batch.Edit(names).Add("Akira");
    batch.Commit();
}
DragonData.Save("Lobby");
```

Container saves, container snapshots and standalone `names.Save(stream)` support string lists. A slot load restores the same instance and can discover string lists before any explicit registration, including on IL2CPP. The string format distinguishes `null` from an empty string, encodes Unicode in UTF-8 and limits each encoded string to 1 MiB. Saves containing string lists require a version that supports them. To replicate committed server edits through a change journal, register the list through `RegisterAuthoritativeStringList` in the Networking package.

## Computed values

Use `ConvertTo` to project a value, `AggregateWith` to combine two values, or `Bindable.Aggregate` to combine two to four typed values or a collection of values of the same type. The result is a read-only handle backed by separate in-memory storage. Reads evaluate against the current sources. Source subscriptions last as long as the result has listeners. A computed change reports its last observed result and the newly evaluated result. Use side-effect-free projection and aggregation functions.

```csharp
var gold = DragonData.GetValue<int>("Player", "Gold");
var gems = DragonData.GetValue<int>("Player", "Gems");

Bindable<bool> canBuy = gold.ConvertTo(amount => amount >= 25);
Bindable<int> currencyTotal = Bindable.Aggregate(gold, gems, (g, s) => g + s);
```

When mixing mutable and read-only inputs in a three- or four-source call, pass the inputs as `Bindable<T>` so C# can infer every type. To copy a computed result into a stored entry, call `destination.Proxy(computed)` or assign its value.

## Save slots

A new persistent container uses the `default` slot. `Save(containerName)` writes that container to its active slot, `Save(containerName, overrideSaveName)` exports a copy under another name, and `SaveAll()` writes each persistent container to its active slot. The default directory is `Application.persistentDataPath/GameSaves`, with files named `ContainerName_SaveName.ddsave`. Use `new DragonDataEnvironment(saveDirectory)` for an isolated set of containers and a custom save directory.

`Load(containerName, saveName)` replaces the container contents and selects the slot after a successful read. Acquire any missing entries you need to write with `GetValue<T>` or `GetReferenceValue<T>` after loading. Refresh views based on scalar values after loading. List subscribers receive a reset after the container has been installed. Proxies apply source updates while their targets exist. Missing files are treated as a no-op. Checksum, layout, or migration failures log an error and restore the previous data and active slot. Save errors propagate to the caller.

Each file ends with a SHA-256 checksum. DragonData writes and verifies a temporary file in the same directory before replacing the destination.

## Migrate saved types

To migrate scalar entries, keep the legacy struct and its layout available, define a new type, and register a converter before loading. DragonData validates the saved layout against the legacy type, then applies one registered conversion per source type, keeping each data name. Distinct keys that migrate to the same type merge into its subcontainer. Duplicate destination keys fail the load.

```csharp
DragonData.SetConverter<LegacyProgress, Progress>(old => new Progress
{
    Level = old.Level,
    Experience = 0
});
DragonData.Load("Player", "default");
```

## Runtime constraints

- For saved `unmanaged` values, persistence requires matching field names, in-memory sizes and offsets, and platform byte order. Process-local pointers and handles represented by `IntPtr` or `UIntPtr` are excluded from saves.
- Use each environment on one thread. Save and load are synchronous. On AOT builds, obtain handles for persisted types or register their converters before loading so the necessary typed subcontainers are available. Getting a handle before loading initializes its key immediately. A successful load replaces these initial entries with the saved contents.
- Reuse `Mutable<T>` and `Bindable<T>` handles for frequently read entries. Reading a stored entry through `Value` uses a cached index and refreshes it on the first read after the storage layout changes.
- For custom structs, implement `IEquatable<T>` to avoid boxing during ordinary equality checks. Fixed-arity computed values evaluate without a temporary values array. The collection overload of `Aggregate` passes a fresh array to its function on each evaluation.

## Run tests

Open the development project and run **Edit Mode** and **Play Mode** tests in Unity Test Runner. To run tests from a package installed through OpenUPM or Git, add Unity Test Framework and include `com.kekchpek.dragon-data` in the `testables` array of the project's `Packages/manifest.json`. If the optional networking package is installed, add `com.kekchpek.dragon-data.networking` to run its tests as well.
