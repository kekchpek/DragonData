using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Kekchpek.DragonData.Tests
{
    public sealed class ReferenceValueTests
    {
        private const string NoSaveContainer = "__NO_SAVE_CONTAINER__";
        private const string Player = "Player";
        private string directory;
        private DragonDataEnvironment environment;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), $"dragondata-{Guid.NewGuid():N}");
            environment = new DragonDataEnvironment(directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        [Test]
        public void RuntimeClassesShareAKeyAndNotifyOnWrites()
        {
            var initial = new ViewState("initial");
            var other = new ViewState("other");
            var value = environment.GetReferenceValue("view", initial);
            Bindable<ViewState> reader = environment.GetReferenceValue<ViewState>("view");
            var observed = new List<ViewState>();
            Action<ViewState> onChange = observed.Add;

            reader.Bind(onChange);
            initial.Caption = "edited";
            value.Set(initial);
            value.ForceSet(initial);
            value.Value = other;
            reader.Unbind(onChange);

            Assert.That(observed, Is.EqualTo(new[] { initial, initial, other }));
            Assert.That(reader.Value, Is.SameAs(other));
            Assert.That(environment.TryGetValue<ViewState>(NoSaveContainer, "view", out var found), Is.True);
            Assert.That(found, Is.SameAs(other));
            Assert.That(environment.RemoveValue<ViewState>(NoSaveContainer, "view"), Is.True);
            Assert.That(environment.TryGetValue<ViewState>(NoSaveContainer, "view", out _), Is.False);
            Assert.That(reader.Value, Is.Null);

            environment.GetReferenceValue("view", other);
            environment.SaveAll();
            environment.Load(NoSaveContainer, "default");
            Assert.That(Directory.Exists(directory), Is.False);
            Assert.That(reader.Value, Is.SameAs(other));
        }

        [Test]
        public void StaticFacadeSupportsRuntimeStringsAndExplicitDefaults()
        {
            var key = $"caption-{Guid.NewGuid():N}";
            try
            {
                var caption = DragonData.GetReferenceValue<string>(key, "hello");
                Assert.That(caption.Value, Is.EqualTo("hello"));
                caption.Value = "world";
                Assert.That(DragonData.TryGetValue<string>(NoSaveContainer, key, out var stored), Is.True);
                Assert.That(stored, Is.EqualTo("world"));
            }
            finally
            {
                DragonData.RemoveValue<string>(NoSaveContainer, key);
            }
        }

        [Test]
        public void APositionalNullForASaveableClassCreatesAnInMemoryEntry()
        {
            var profile = environment.GetReferenceValue<Profile>("profile", null);

            Assert.That(profile.Value, Is.Null);
            Assert.That(environment.TryGetValue<Profile>(NoSaveContainer, "profile", out var found), Is.True);
            Assert.That(found, Is.Null);
        }

        [Test]
        public void AProxyFollowsComputedValuesWithReferenceInputsAndOutputs()
        {
            var source = environment.GetReferenceValue("view", new ViewState("hi"));
            var punctuation = environment.GetReferenceValue("punctuation", defaultValue: "!");
            var target = environment.GetReferenceValue<string>("caption");
            var computed = source.ConvertTo(value => value.Caption).AggregateWith(punctuation, (text, suffix) => text + suffix);
            var observed = new List<string>();
            RefChangeHandler<string> onChange = (in string value) => observed.Add(value);
            target.Bind(onChange, callImmediately: false);

            target.Proxy(computed);
            source.Set(new ViewState("bye"));
            punctuation.Set("?");
            target.StopProxying();
            source.Set(new ViewState("ignored"));

            Assert.That(observed, Is.EqualTo(new[] { "hi!", "bye!", "bye?" }));
            Assert.That(target.Value, Is.EqualTo("bye?"));
            Assert.That(computed.Value, Is.EqualTo("ignored?"));
        }

        [TestCase(typeof(DragonData))]
        [TestCase(typeof(DragonDataEnvironment))]
        public void ValueGettersExposeSeparateGenericConstraints(Type api)
        {
            var methods = api.GetMethods();
            var valueGetters = methods.Where(method => method.Name == nameof(DragonData.GetValue)).ToArray();
            Assert.That(valueGetters, Has.Length.EqualTo(4));
            foreach (var method in valueGetters)
            {
                var parameter = method.GetGenericArguments().Single();
                var attributes = parameter.GetCustomAttributesData().Select(attribute => attribute.AttributeType.FullName);
                Assert.That(attributes, Does.Contain("System.Runtime.CompilerServices.IsUnmanagedAttribute"), method.ToString());
            }

            var referenceGetters = methods.Where(method => method.Name == nameof(DragonData.GetReferenceValue)).ToArray();
            Assert.That(referenceGetters.Select(method => method.GetParameters().Length), Is.EquivalentTo(new[] { 2, 3 }));
            foreach (var method in referenceGetters)
            {
                var parameters = method.GetParameters();
                var parameter = method.GetGenericArguments().Single();
                var expectedAttributes = GenericParameterAttributes.ReferenceTypeConstraint;
                var expectedTypes = Type.EmptyTypes;
                if (parameters.Length == 3)
                {
                    expectedAttributes |= GenericParameterAttributes.DefaultConstructorConstraint;
                    expectedTypes = new[] { typeof(ISaveableObject) };
                }

                Assert.That(parameter.GenericParameterAttributes, Is.EqualTo(expectedAttributes), method.ToString());
                Assert.That(parameter.GetGenericParameterConstraints(), Is.EqualTo(expectedTypes), method.ToString());
                Assert.That(parameters.Last().HasDefaultValue, Is.True, method.ToString());
                Assert.That(parameters.Last().DefaultValue, Is.Null, method.ToString());
            }
        }

        [Test]
        public void ObjectEntriesRoundTripAlongsideUnmanagedValuesAndLists()
        {
            var first = new Profile { Name = "Ира", Points = 10 };
            var second = new Profile { Name = "Second profile with longer data", Points = 20 };
            environment.GetReferenceValue(Player, "same key", first);
            environment.GetReferenceValue(Player, "second", second);
            environment.GetReferenceValue<Profile>(Player, "null");
            environment.GetReferenceValue(Player, "same key", new Blob { Bytes = new byte[] { 23 } });
            environment.GetValue(Player, "same key", 37);
            environment.GetList<int>(Player, "same key").AddRange(new[] { 4, 9 });
            var runtime = environment.GetReferenceValue("same key", new Profile { Points = -1 });
            first.Points = 12;
            environment.SaveAll();
            Assert.That(runtime.Value.Points, Is.EqualTo(-1));

            var restored = new DragonDataEnvironment(directory);
            restored.Load(Player, "default");
            Assert.That(restored.TryGetValue<Profile>(Player, "same key", out var storedFirst), Is.True);
            Assert.That(restored.TryGetValue<Profile>(Player, "second", out var storedSecond), Is.True);
            Assert.That(storedFirst, Is.Not.SameAs(first));
            Assert.That(storedSecond, Is.Not.SameAs(second));
            Assert.That(storedFirst.Name, Is.EqualTo("Ира"));
            Assert.That(storedFirst.Points, Is.EqualTo(12));
            Assert.That(storedSecond.Name, Is.EqualTo(second.Name));
            Assert.That(storedSecond.Points, Is.EqualTo(20));
            Assert.That(restored.TryGetValue<Profile>(Player, "null", out var empty), Is.True);
            Assert.That(empty, Is.Null);
            Assert.That(restored.GetReferenceValue<Blob>(Player, "same key").Value.Bytes, Is.EqualTo(new byte[] { 23 }));
            Assert.That(restored.GetValue<int>(Player, "same key").Value, Is.EqualTo(37));
            var list = restored.GetList<int>(Player, "same key");
            Assert.That(list.Count, Is.EqualTo(2));
            Assert.That(list[0], Is.EqualTo(4));
            Assert.That(list[1], Is.EqualTo(9));
        }

        [Test]
        public void SlotsReplaceClassInstancesAndKeepExistingSubscriptions()
        {
            var original = new Profile { Name = "older", Points = 8 };
            var value = environment.GetReferenceValue(Player, "profile", original);
            environment.Save(Player, "older-slot");
            var newer = new Profile { Name = "newer", Points = 13 };
            value.Set(newer);
            environment.GetReferenceValue(Player, "new key", new Profile { Name = "new key" });
            environment.Save(Player);
            var observed = new List<Profile>();
            value.Bind(observed.Add, callImmediately: false);

            environment.Load(Player, "older-slot");
            var loaded = value.Value;
            Assert.That(loaded, Is.Not.SameAs(original));
            Assert.That(loaded, Is.Not.SameAs(newer));
            Assert.That(loaded.Name, Is.EqualTo("older"));
            Assert.That(loaded.Points, Is.EqualTo(8));
            Assert.That(environment.TryGetValue<Profile>(Player, "new key", out _), Is.False);
            Assert.That(newer.Points, Is.EqualTo(13));
            Assert.That(observed, Is.Empty);

            loaded.Points = 99;
            value.ForceSet(loaded);
            Assert.That(observed, Is.EqualTo(new[] { loaded }));
            environment.Save(Player);
            environment.Load(Player, "older-slot");
            Assert.That(value.Value, Is.Not.SameAs(loaded));
            Assert.That(value.Value.Points, Is.EqualTo(99));

            Assert.That(environment.RemoveValue<Profile>(Player, "profile"), Is.True);
            environment.Save(Player);
            var restored = new DragonDataEnvironment(directory);
            restored.Load(Player, "older-slot");
            Assert.That(restored.TryGetValue<Profile>(Player, "profile", out _), Is.False);
        }

        [Test]
        public void ObjectReadersSeeOnlyTheirPayloadAndDistinguishEmptyPayloadsFromNull()
        {
            var bytes = new byte[] { 0, 3, 5, 255 };
            environment.GetReferenceValue(Player, "bytes", new Blob { Bytes = bytes });
            environment.GetReferenceValue(Player, "empty", new Blob { Bytes = Array.Empty<byte>() });
            environment.GetReferenceValue<Blob>(Player, "null");
            environment.Save(Player);

            var restored = new DragonDataEnvironment(directory);
            restored.Load(Player, "default");
            Assert.That(restored.GetReferenceValue<Blob>(Player, "bytes").Value.Bytes, Is.EqualTo(bytes));
            Assert.That(restored.GetReferenceValue<Blob>(Player, "empty").Value.Bytes, Is.Empty);
            Assert.That(restored.TryGetValue<Blob>(Player, "null", out var empty), Is.True);
            Assert.That(empty, Is.Null);
        }

        [TestCase(-1)]
        [TestCase(int.MaxValue)]
        public void ObjectReaderRejectsInvalidCounts(int count)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(count);
            stream.Position = 0;
            using var reader = new BinaryReader(stream);
            var subcontainer = new SaveableObjectSubcontainer<Blob>();

            Assert.That(Assert.Throws<InvalidDataException>(() => subcontainer.Read(reader)).Message,
                Does.Contain("object count"));
        }

        [TestCase(-2)]
        [TestCase(2)]
        public void ObjectReaderRejectsInvalidLengths(int length)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(1);
            writer.Write("entry");
            writer.Write(length);
            writer.Write((byte)42);
            stream.Position = 0;
            using var reader = new BinaryReader(stream);
            var subcontainer = new SaveableObjectSubcontainer<Blob>();

            Assert.That(Assert.Throws<InvalidDataException>(() => subcontainer.Read(reader)).Message,
                Does.Contain("object length"));
        }

        [Test]
        public void ObjectReaderRejectsDuplicateKeysEvenWhenTheFirstValueIsNull()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(2);
            for (var index = 0; index < 2; index++)
            {
                writer.Write("entry");
                writer.Write(-1);
            }
            stream.Position = 0;
            using var reader = new BinaryReader(stream);
            var subcontainer = new SaveableObjectSubcontainer<Blob>();

            Assert.That(Assert.Throws<InvalidDataException>(() => subcontainer.Read(reader)).Message,
                Does.Contain("object key"));
        }

        [Test]
        public void ObjectReaderRejectsUnconsumedPayloadBytes()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(1);
            writer.Write("entry");
            writer.Write(65);
            writer.Write(new byte[65]);
            stream.Position = 0;
            using var reader = new BinaryReader(stream);
            var subcontainer = new SaveableObjectSubcontainer<Blob>();

            Assert.That(Assert.Throws<InvalidDataException>(() => subcontainer.Read(reader)).Message,
                Does.Contain("did not consume"));
        }

        [Test]
        public void ObjectLoadFailureKeepsThePreviousValuesReferencesAndSlot()
        {
            var score = environment.GetValue(Player, "score", 5);
            var fault = environment.GetReferenceValue(Player, "fault", new FaultyState { Value = -1 });
            environment.Save(Player, "broken");
            var brokenPath = Path.Combine(directory, "Player_broken.ddsave");
            var savedBytes = File.ReadAllBytes(brokenPath);
            var live = new FaultyState { Value = 41 };
            score.Set(9);
            fault.Set(live);

            LogAssert.Expect(LogType.Error, new Regex("DragonData could not load 'Player/broken'.*Object load failed"));
            environment.Load(Player, "broken");

            Assert.That(score.Value, Is.EqualTo(9));
            Assert.That(fault.Value, Is.SameAs(live));
            Assert.That(live.Value, Is.EqualTo(41));
            environment.Save(Player);
            Assert.That(File.ReadAllBytes(brokenPath), Is.EqualTo(savedBytes));
            Assert.That(File.Exists(Path.Combine(directory, "Player_default.ddsave")), Is.True);
        }

        [Test]
        public void ObjectSaveFailureLeavesThePreviousFileReadable()
        {
            var fault = environment.GetReferenceValue(Player, "fault", new FaultyState { Value = 41 });
            environment.Save(Player);
            fault.Value.Value = -2;

            Assert.That(Assert.Throws<InvalidOperationException>(() => environment.Save(Player)).Message,
                Does.Contain("Object save failed"));
            Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
            var restored = new DragonDataEnvironment(directory);
            restored.Load(Player, "default");
            Assert.That(restored.GetReferenceValue<FaultyState>(Player, "fault").Value.Value, Is.EqualTo(41));
        }

        [Test]
        public void ConcreteBaseSlotsRejectDerivedInstancesAtSave()
        {
            var value = environment.GetReferenceValue<Profile>(Player, "profile", new Profile { Name = "base instance" });
            environment.Save(Player);
            value.Set(new DerivedProfile { Name = "derived instance" });

            Assert.Throws<InvalidOperationException>(() => environment.Save(Player));
            var restored = new DragonDataEnvironment(directory);
            restored.Load(Player, "default");
            Assert.That(restored.GetReferenceValue<Profile>(Player, "profile").Value.Name, Is.EqualTo("base instance"));
        }

        private sealed class ViewState
        {
            internal string Caption;

            internal ViewState(string caption) => Caption = caption;
        }

        public class Profile : ISaveableObject
        {
            internal string Name;
            internal int Points;

            public void Save(BinaryWriter writer)
            {
                writer.Write(Name);
                writer.Write(Points);
            }

            public void Load(BinaryReader reader)
            {
                Name = reader.ReadString();
                Points = reader.ReadInt32();
            }
        }

        public sealed class DerivedProfile : Profile { }

        public sealed class Blob : ISaveableObject
        {
            internal byte[] Bytes;

            public void Save(BinaryWriter writer) => writer.Write(Bytes);
            public void Load(BinaryReader reader) => Bytes = reader.ReadBytes(64);
        }

        public sealed class FaultyState : ISaveableObject
        {
            internal int Value;

            public void Save(BinaryWriter writer)
            {
                writer.Write(Value);
                if (Value == -2)
                    throw new InvalidOperationException("Object save failed.");
            }

            public void Load(BinaryReader reader)
            {
                Value = reader.ReadInt32();
                if (Value == -1)
                    throw new InvalidOperationException("Object load failed.");
            }
        }
    }
}
