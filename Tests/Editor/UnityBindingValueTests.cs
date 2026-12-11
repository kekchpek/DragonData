using System;
using System.IO;
using NUnit.Framework;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Kekchpek.DragonData.Tests
{
    public sealed class UnityBindingValueTests
    {
        [Test]
        public void ExplicitDefaultsShareTypedEntriesWithGetValue()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var pose = new TransformData(Vector3.right, Quaternion.identity, Vector3.one);
            var transform = environment.GetTransformBinding("game", "player", pose);
            var rigidbody = environment.GetRigidbodyBinding("game", "player", new RigidbodyData { Mass = 2.5f });

            Assert.That(environment.TryGetValue<TransformData>("game", "player", out var storedPose), Is.True);
            Assert.That(storedPose, Is.EqualTo(pose));
            Assert.That(environment.TryGetValue<RigidbodyData>("game", "player", out var storedBody), Is.True);
            Assert.That(storedBody.Mass, Is.EqualTo(2.5f));
            Assert.That(environment.GetTransformBinding("game", "player", default).Value, Is.EqualTo(pose));
            Assert.That(environment.GetRigidbodyBinding("game", "player", default).Value.Mass, Is.EqualTo(2.5f));

            var updated = new TransformData(Vector3.up, Quaternion.identity, Vector3.one * 2);
            transform.Value = updated;
            environment.GetValue<RigidbodyData>("game", "player").Set(new RigidbodyData { Mass = 4 });
            Assert.That(environment.GetValue<TransformData>("game", "player").Value, Is.EqualTo(updated));
            Assert.That(rigidbody.Value.Mass, Is.EqualTo(4));
        }

        [Test]
        public void MissingHandlesReadUsableDefaultsUntilAnEntryIsCreated()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var transform = environment.GetTransformBinding("game", "player");
            var rigidbody = environment.GetRigidbodyBinding("game", "player");

            Assert.That(transform.Value.LocalPosition, Is.EqualTo(Vector3.zero));
            Assert.That(transform.Value.LocalRotation, Is.EqualTo(Quaternion.identity));
            Assert.That(transform.Value.LocalScale, Is.EqualTo(Vector3.one));
            Assert.That(rigidbody.Value.Mass, Is.GreaterThan(0));
            Assert.That(rigidbody.Value.Rotation, Is.EqualTo(Quaternion.identity));
            Assert.That(environment.TryGetValue<TransformData>("game", "player", out _), Is.False);
            Assert.That(environment.TryGetValue<RigidbodyData>("game", "player", out _), Is.False);

            transform.Value = new TransformData(Vector3.back, Quaternion.identity, Vector3.one);
            rigidbody.Value = new RigidbodyData { Mass = 3 };
            Assert.That(environment.TryGetValue<TransformData>("game", "player", out var storedPose), Is.True);
            Assert.That(storedPose.LocalPosition, Is.EqualTo(Vector3.back));
            Assert.That(environment.TryGetValue<RigidbodyData>("game", "player", out var storedBody), Is.True);
            Assert.That(storedBody.Mass, Is.EqualTo(3));
        }

        [Test]
        public void SharedBindingOverloadsSupportInMemoryAndNamedEntries()
        {
            const string inMemoryContainer = "__NO_SAVE_CONTAINER__";
            const string gameContainer = "UnityBindingTests";
            var name = "player-" + Guid.NewGuid().ToString("N");
            var pose = new TransformData(Vector3.forward, Quaternion.identity, Vector3.one);
            try
            {
                var inMemoryPose = DragonData.GetTransformBinding(name, pose);
                var inMemoryBody = DragonData.GetRigidbodyBinding(name, new RigidbodyData { Mass = 5 });
                var savedPose = DragonData.GetTransformBinding(gameContainer, name, new TransformData(Vector3.zero, Quaternion.identity, Vector3.one));
                var savedBody = DragonData.GetRigidbodyBinding(gameContainer, name, new RigidbodyData { Mass = 8 });

                Assert.That(DragonData.GetTransformBinding(name).Value, Is.EqualTo(inMemoryPose.Value));
                Assert.That(DragonData.GetRigidbodyBinding(name).Value.Mass, Is.EqualTo(inMemoryBody.Value.Mass));
                Assert.That(DragonData.GetTransformBinding(gameContainer, name).Value, Is.EqualTo(savedPose.Value));
                Assert.That(DragonData.GetRigidbodyBinding(gameContainer, name).Value.Mass, Is.EqualTo(savedBody.Value.Mass));
                Assert.That(savedPose.Value, Is.Not.EqualTo(inMemoryPose.Value));
                Assert.That(savedBody.Value.Mass, Is.Not.EqualTo(inMemoryBody.Value.Mass));
            }
            finally
            {
                DragonData.RemoveValue<TransformData>(inMemoryContainer, name);
                DragonData.RemoveValue<RigidbodyData>(inMemoryContainer, name);
                DragonData.RemoveValue<TransformData>(gameContainer, name);
                DragonData.RemoveValue<RigidbodyData>(gameContainer, name);
            }
        }

        [Test]
        public void RigidbodyAccelerationUsesSampleTimeAndKeepsAnUnchangedChannelBetweenPhysicsSteps()
        {
            var start = RigidbodyData.Default;
            var moving = start;
            moving.LinearVelocity = Vector3.right * 2;
            moving.AngularVelocity = Vector3.up * 3;
            moving.MeasureAcceleration(in start, 0.5f);
            Assert.That(moving.Acceleration, Is.EqualTo(Vector3.right * 4));
            Assert.That(moving.AngularAcceleration, Is.EqualTo(Vector3.up * 6));

            var betweenSteps = moving;
            betweenSteps.LinearVelocity = Vector3.forward;
            betweenSteps.MeasureAcceleration(in moving, 0);
            Assert.That(betweenSteps.Acceleration, Is.EqualTo(Vector3.zero));
            Assert.That(betweenSteps.AngularAcceleration, Is.EqualTo(moving.AngularAcceleration));

            var steady = betweenSteps;
            steady.MeasureAcceleration(in betweenSteps, 0.25f);
            Assert.That(steady.Acceleration, Is.EqualTo(Vector3.zero));
            Assert.That(steady.AngularAcceleration, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void TransformAndRigidbodyDataRoundTripThroughANamedSave()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"dragondata-{Guid.NewGuid():N}");
            try
            {
                var source = new DragonDataEnvironment(directory);
                var pose = new TransformData(Vector3.right, Quaternion.Euler(30, 0, 0), new Vector3(3, 4, 5));
                var body = new RigidbodyData
                {
                    Position = Vector3.up,
                    Rotation = Quaternion.identity,
                    LinearVelocity = Vector3.forward,
                    AngularVelocity = Vector3.left,
                    Mass = 3,
                    LinearDamping = 0.1f,
                    AngularDamping = 0.2f,
                    UseGravity = true
                };
                var previous = RigidbodyData.Default;
                body.MeasureAcceleration(in previous, 0.25f);
                source.GetTransformBinding("game", "player", pose);
                source.GetRigidbodyBinding("game", "player", body);
                source.Save("game");

                var restored = new DragonDataEnvironment(directory);
                restored.Load("game", "default");

                Assert.That(restored.GetTransformBinding("game", "player").Value, Is.EqualTo(pose));
                Assert.That(restored.GetRigidbodyBinding("game", "player").Value, Is.EqualTo(body));
            }
            finally
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
        }

        [Test]
        public void TransformDataUsesLessStorageThanAMatrix()
        {
            Assert.That(UnsafeUtility.SizeOf<TransformData>(), Is.LessThan(UnsafeUtility.SizeOf<Matrix4x4>()));
        }

        [Test]
        public void UnbindingAgainFromTheUnsubscribeCallbackReleasesTheComponentOnce()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var data = environment.GetValue("game", "pose", TransformData.Identity);
            var sceneObject = new GameObject("bound object");
            try
            {
                var target = sceneObject.transform;
                var binding = environment.GetTransformBinding("game", "pose");
                binding.Bind(target);
                var cleared = 0;
                data.OnSubscriptionsCleared += () =>
                {
                    cleared++;
                    binding.Unbind(target);
                };

                binding.Unbind(target);
                Assert.That(cleared, Is.EqualTo(1));
                Assert.That(sceneObject.GetComponents<MonoBehaviour>(), Is.Empty);
            }
            finally
            {
                Object.DestroyImmediate(sceneObject);
            }
        }

        [Test]
        public void DuplicateBindsShareOneRegistrationForEachTargetAndTypedKey()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var sceneObject = new GameObject("bound object");
            try
            {
                var target = sceneObject.transform;
                var body = sceneObject.AddComponent<Rigidbody>();
                var poseData = environment.GetValue("game", "player", TransformData.Identity);
                var bodyData = environment.GetValue("game", "player", RigidbodyData.Capture(body));
                var poseSubscriptions = 0;
                var bodySubscriptions = 0;
                var poseCleared = 0;
                var bodyCleared = 0;
                poseData.OnAnySubscription += () => poseSubscriptions++;
                bodyData.OnAnySubscription += () => bodySubscriptions++;
                poseData.OnSubscriptionsCleared += () => poseCleared++;
                bodyData.OnSubscriptionsCleared += () => bodyCleared++;

                var transformBinding = environment.GetTransformBinding("game", "player");
                var bodyBinding = environment.GetRigidbodyBinding("game", "player");
                transformBinding.Bind(target);
                environment.GetTransformBinding("game", "player").Bind(target);
                bodyBinding.Bind(body);
                environment.GetRigidbodyBinding("game", "player").Bind(body);
                Assert.That(poseSubscriptions, Is.EqualTo(1));
                Assert.That(bodySubscriptions, Is.EqualTo(1));

                transformBinding.Unbind(target);
                Assert.That(poseCleared, Is.EqualTo(1));
                Assert.That(bodyCleared, Is.Zero);
                Assert.That(sceneObject.GetComponents<DragonDataSynchronizer>(), Has.Length.EqualTo(1));

                bodyBinding.Unbind(body);
                Assert.That(bodyCleared, Is.EqualTo(1));
                Assert.That(sceneObject.GetComponents<DragonDataSynchronizer>(), Is.Empty);
            }
            finally
            {
                Object.DestroyImmediate(sceneObject);
            }
        }

        [Test]
        public void RebindingFromTheUnsubscribeCallbackKeepsTheSynchronizer()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var sceneObject = new GameObject("bound object");
            try
            {
                var target = sceneObject.transform;
                var original = environment.GetTransformBinding("game", "original", TransformData.Identity);
                var replacement = environment.GetTransformBinding("game", "replacement", TransformData.Identity);
                var originalData = environment.GetValue<TransformData>("game", "original");
                var replacementData = environment.GetValue<TransformData>("game", "replacement");
                var replacementSubscriptions = 0;
                replacementData.OnAnySubscription += () => replacementSubscriptions++;
                original.Bind(target);
                var synchronizer = sceneObject.GetComponent<DragonDataSynchronizer>();
                originalData.OnSubscriptionsCleared += () => replacement.Bind(target);

                original.Unbind(target);
                Assert.That(replacementSubscriptions, Is.EqualTo(1));
                Assert.That(sceneObject.GetComponent<DragonDataSynchronizer>(), Is.SameAs(synchronizer));

                replacement.Unbind(target);
                Assert.That(sceneObject.GetComponents<DragonDataSynchronizer>(), Is.Empty);
            }
            finally
            {
                Object.DestroyImmediate(sceneObject);
            }
        }

        [Test]
        public void UnbindAcceptsNullAndDestroyedTargets()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var transformBinding = environment.GetTransformBinding("pose");
            var bodyBinding = environment.GetRigidbodyBinding("body");

            var sceneObject = new GameObject("destroyed object");
            var target = sceneObject.transform;
            var body = sceneObject.AddComponent<Rigidbody>();
            Object.DestroyImmediate(sceneObject);

            Assert.DoesNotThrow(() => transformBinding.Unbind(null));
            Assert.DoesNotThrow(() => transformBinding.Unbind(target));
            Assert.DoesNotThrow(() => bodyBinding.Unbind(null));
            Assert.DoesNotThrow(() => bodyBinding.Unbind(body));
        }

        [TestCase(typeof(TransformBinding), typeof(Transform))]
        [TestCase(typeof(RigidbodyBinding), typeof(Rigidbody))]
        public void BindReturnsVoid(Type bindingType, Type targetType)
        {
            var bind = bindingType.GetMethod(nameof(TransformBinding.Bind), new[] { targetType });
            Assert.That(bind?.ReturnType, Is.EqualTo(typeof(void)));
        }

        [Test]
        public void BindingRejectsNullUnityTargets()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            Assert.Throws<ArgumentNullException>(() => environment.GetTransformBinding("pose").Bind(null));
            Assert.Throws<ArgumentNullException>(() => environment.GetRigidbodyBinding("body").Bind(null));
            Assert.Throws<ArgumentNullException>(() => TransformData.Capture(null));
            Assert.Throws<ArgumentNullException>(() => RigidbodyData.Capture(null));
        }
    }
}
