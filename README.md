# DragonData

DragonData stores application data in named Unity containers and provides typed handles for reading, writing, and observing values. Each entry is identified by its container name, value type, and data name. Containers also hold named `HyperList<T>` collections.

## Install

DragonData requires Unity 6.2 or later. Run this command from your Unity project folder using the OpenUPM CLI. [OpenUPM CLI setup](https://openupm.com/docs/getting-started-cli.html)

```sh
openupm add com.kekchpek.dragon-data
```

You can also open **Window → Package Manager** in Unity, select **+ → Install package from git URL**, and enter `https://github.com/kekchpek/DragonData.git#v0.4.1`.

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

`DragonData.GetList<T>(containerName, listName)` and the matching `DragonDataEnvironment` method return a shared `HyperList<T>` with `unmanaged` elements. The container, element type and list name identify the list. Lists and scalar values have independent keys. A new list is empty. Saving a persistent container includes each list's elements in order.

```csharp
DragonData.Load("Player", "default");
var inventory = DragonData.GetList<int>("Player", "Inventory");
inventory.Add(42);
DragonData.Save("Player");
```

`Load` creates any saved lists that are missing from the container, including lists with new names or element types. Call `GetList<T>` afterward to retrieve the loaded contents. Existing list instances receive the loaded contents in place, and a list absent from the slot is emptied. Obtain fresh spans or element references after loading or after operations that move elements or replace the backing array.

Mono can resolve saved element types dynamically. On AOT builds, call `GetList<T>` once for each persisted element type in the same environment before loading. That registration covers every list name and container for that type in the environment.

Call `list.Save(stream)` and `list.Load(stream)` to write and read an individual list from the stream's current position. Both methods leave the stream open. `Load` validates the element type, layout and byte order before replacing the contents. Container saves with lists require a DragonData version that supports lists, and current DragonData can read earlier container saves.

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

`Load(containerName, saveName)` replaces the container contents and selects the slot after a successful read. Acquire any missing entries you need to write with `GetValue<T>` or `GetReferenceValue<T>` after loading. Refresh any views after loading, since change handlers run on writes and proxy updates. Proxies apply source updates while their targets exist. Missing files are treated as a no-op. Checksum, layout, or migration failures log an error and restore the previous data and active slot. Save errors propagate to the caller.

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
- Reuse handles on frequently executed paths. For custom structs, implement `IEquatable<T>` to avoid boxing during ordinary equality checks. Fixed-arity computed values evaluate without a temporary values array. The collection overload of `Aggregate` passes a fresh array to its function on each evaluation.

## Run tests

Open the development project and run **EditMode** tests in Unity Test Runner. To run tests from a package installed through OpenUPM or Git, add Unity Test Framework and include `com.kekchpek.dragon-data` in the `testables` array of the project's `Packages/manifest.json`.
