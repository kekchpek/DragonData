using System;
using System.Collections;
using System.IO;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Kekchpek.DragonData.Tests
{
    public sealed class UnityBindingTests
    {
        [UnityTest]
        public IEnumerator TransformAndRigidbodyShareOneSynchronizerAndDisconnectIndependently()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var sceneObject = new GameObject("bound object");
            var otherObject = new GameObject("other object");
            try
            {
                var target = sceneObject.transform;
                var body = sceneObject.AddComponent<Rigidbody>();
                body.isKinematic = true;
                var transformBinding = environment.GetTransformBinding("game", "pose", TransformData.Identity);
                var bodyBinding = environment.GetRigidbodyBinding("game", "body", RigidbodyData.Capture(body));
                var poseData = environment.GetValue<TransformData>("game", "pose");
                var bodyData = environment.GetValue<RigidbodyData>("game", "body");
                var poseCleared = 0;
                var bodyCleared = 0;
                poseData.OnSubscriptionsCleared += () => poseCleared++;
                bodyData.OnSubscriptionsCleared += () => bodyCleared++;

                transformBinding.Bind(target);
                var synchronizer = sceneObject.GetComponent<DragonDataSynchronizer>();
                Assert.That(synchronizer, Is.Not.Null);
                bodyBinding.Bind(body);
                Assert.That(sceneObject.GetComponents<DragonDataSynchronizer>(), Is.EqualTo(new[] { synchronizer }));

                environment.GetTransformBinding("game", "other-pose").Unbind(target);
                new DragonDataEnvironment(Path.GetTempPath()).GetTransformBinding("game", "pose").Unbind(target);
                transformBinding.Unbind(otherObject.transform);
                yield return null;
                Assert.That(poseCleared, Is.Zero);
                Assert.That(bodyCleared, Is.Zero);

                transformBinding.Unbind(target);
                transformBinding.Unbind(target);
                Assert.That(poseCleared, Is.EqualTo(1));
                Assert.That(bodyCleared, Is.Zero);
                poseData.Value = new TransformData(Vector3.zero, Quaternion.identity, Vector3.one * 2);
                body.mass = 3;
                yield return null;
                Assert.That(target.localScale, Is.EqualTo(Vector3.one));
                Assert.That(bodyData.Value.Mass, Is.EqualTo(3));

                transformBinding.Bind(target);
                Assert.That(sceneObject.GetComponent<DragonDataSynchronizer>(), Is.SameAs(synchronizer));
                bodyBinding.Unbind(body);
                Assert.That(bodyCleared, Is.EqualTo(1));
                yield return null;
                Assert.That(target.localScale, Is.EqualTo(Vector3.one * 2));

                bodyBinding.Bind(body);
                bodyBinding.Unbind(body);
                bodyBinding.Unbind(body);
                Assert.That(bodyCleared, Is.EqualTo(2));
                Assert.That(poseCleared, Is.EqualTo(1));

                transformBinding.Unbind(target);
                yield return null;
                yield return null;
                Assert.That(poseCleared, Is.EqualTo(2));
                Assert.That(sceneObject.GetComponents<DragonDataSynchronizer>(), Is.Empty);
            }
            finally
            {
                Object.Destroy(otherObject);
                Object.Destroy(sceneObject);
            }
        }

        [UnityTest]
        public IEnumerator RebindingBeforeAnEmptySynchronizerIsDestroyedKeepsTheReplacement()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var sceneObject = new GameObject("bound object");
            try
            {
                var target = sceneObject.transform;
                var binding = environment.GetTransformBinding("game", "pose", TransformData.Identity);
                binding.Bind(target);
                var synchronizer = sceneObject.GetComponent<DragonDataSynchronizer>();

                binding.Unbind(target);
                binding.Bind(target);
                Assert.That(sceneObject.GetComponents<DragonDataSynchronizer>(), Is.EqualTo(new[] { synchronizer }));

                binding.Value = new TransformData(Vector3.up, Quaternion.identity, Vector3.one);
                yield return null;
                yield return null;
                Assert.That(sceneObject.GetComponent<DragonDataSynchronizer>(), Is.SameAs(synchronizer));
                Assert.That(target.localPosition, Is.EqualTo(Vector3.up));

                binding.Unbind(target);
                yield return null;
                yield return null;
                Assert.That(sceneObject.GetComponents<DragonDataSynchronizer>(), Is.Empty);
            }
            finally
            {
                Object.Destroy(sceneObject);
            }
        }

        [UnityTest]
        public IEnumerator UnbindingAnEntryDuringDispatchStillSyncsTheFollowingEntryInThatFrame()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var sceneObject = new GameObject("bound object");
            try
            {
                var target = sceneObject.transform;
                var first = environment.GetTransformBinding("game", "first-pose", TransformData.Identity);
                var removed = environment.GetTransformBinding("game", "removed-pose", TransformData.Identity);
                var following = environment.GetTransformBinding("game", "following-pose", TransformData.Identity);
                first.Bind(target);
                removed.Bind(target);
                following.Bind(target);
                yield return null;

                var removalFrame = -1;
                var followingFrame = -1;
                var firstData = environment.GetValue<TransformData>("game", "first-pose");
                var followingData = environment.GetValue<TransformData>("game", "following-pose");
                firstData.Bind(() =>
                {
                    removalFrame = Time.frameCount;
                    removed.Unbind(target);
                }, callImmediately: false);
                followingData.Bind(() => followingFrame = Time.frameCount, callImmediately: false);

                target.localPosition = Vector3.up;
                yield return null;

                Assert.That(first.Value.LocalPosition, Is.EqualTo(Vector3.up));
                Assert.That(removed.Value, Is.EqualTo(TransformData.Identity));
                Assert.That(following.Value.LocalPosition, Is.EqualTo(Vector3.up));
                Assert.That(removalFrame, Is.GreaterThanOrEqualTo(0));
                Assert.That(followingFrame, Is.EqualTo(removalFrame));
            }
            finally
            {
                Object.Destroy(sceneObject);
            }
        }

        [UnityTest]
        public IEnumerator DestroyingTheSharedSynchronizerDisconnectsEveryRegistration()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var sceneObject = new GameObject("bound object");
            try
            {
                var target = sceneObject.transform;
                var body = sceneObject.AddComponent<Rigidbody>();
                body.isKinematic = true;
                var bodyState = RigidbodyData.Capture(body);
                var firstPose = environment.GetValue("game", "first-pose", TransformData.Identity);
                var secondPose = environment.GetValue("game", "second-pose", TransformData.Identity);
                var bodyData = environment.GetValue("game", "body", bodyState);
                var poseCleared = 0;
                var bodyCleared = 0;
                firstPose.OnSubscriptionsCleared += () => poseCleared++;
                secondPose.OnSubscriptionsCleared += () => poseCleared++;
                bodyData.OnSubscriptionsCleared += () => bodyCleared++;
                environment.GetTransformBinding("game", "first-pose").Bind(target);
                environment.GetTransformBinding("game", "second-pose").Bind(target);
                environment.GetRigidbodyBinding("game", "body").Bind(body);

                Object.Destroy(sceneObject.GetComponent<DragonDataSynchronizer>());
                yield return null;
                Assert.That(poseCleared, Is.EqualTo(2));
                Assert.That(bodyCleared, Is.EqualTo(1));

                firstPose.Value = new TransformData(Vector3.up, Quaternion.identity, Vector3.one);
                secondPose.Value = new TransformData(Vector3.down, Quaternion.identity, Vector3.one);
                bodyState.Mass = 7;
                bodyData.Value = bodyState;
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(Vector3.zero));
                Assert.That(body.mass, Is.Not.EqualTo(bodyState.Mass));
                Assert.That(sceneObject.GetComponents<DragonDataSynchronizer>(), Is.Empty);
            }
            finally
            {
                Object.Destroy(sceneObject);
            }
        }

        [UnityTest]
        public IEnumerator TransformSeedsLocalPoseAndPublishesConsecutiveSceneChanges()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var binding = environment.GetTransformBinding("game", "pose");
            var parent = new GameObject("parent");
            var sceneObject = new GameObject("bound object");
            try
            {
                parent.transform.position = new Vector3(100, 200, 300);
                var target = sceneObject.transform;
                target.SetParent(parent.transform, worldPositionStays: false);
                var initial = new TransformData(new Vector3(1, 2, 3), Quaternion.Euler(0, 90, 0), new Vector3(2, 3, 4));
                target.SetLocalPositionAndRotation(initial.LocalPosition, initial.LocalRotation);
                target.localScale = initial.LocalScale;

                binding.Bind(target);
                yield return null;

                var data = environment.GetValue<TransformData>("game", "pose");
                Assert.That(data.Value.LocalPosition, Is.EqualTo(initial.LocalPosition));
                Assert.That(Quaternion.Angle(data.Value.LocalRotation, initial.LocalRotation), Is.LessThan(0.01f));
                Assert.That(data.Value.LocalScale, Is.EqualTo(initial.LocalScale));
                var writes = 0;
                data.Bind(() => writes++, callImmediately: false);

                target.localPosition = Vector3.left;
                yield return null;
                Assert.That(binding.Value.LocalPosition, Is.EqualTo(Vector3.left));

                target.localPosition = Vector3.right;
                yield return null;
                Assert.That(binding.Value.LocalPosition, Is.EqualTo(Vector3.right));

                yield return null;
                Assert.That(writes, Is.EqualTo(2));
            }
            finally
            {
                Object.Destroy(sceneObject);
                Object.Destroy(parent);
            }
        }

        [UnityTest]
        public IEnumerator TransformAppliesExistingDataAndLatestDataWinsAFrameConflict()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var saved = new TransformData(Vector3.right, Quaternion.identity, Vector3.one * 2);
            var data = environment.GetValue("game", "pose", saved);
            var binding = environment.GetTransformBinding("game", "pose");
            var sceneObject = new GameObject("bound object");
            try
            {
                var target = sceneObject.transform;
                binding.Bind(target);
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(saved.LocalPosition));
                Assert.That(target.localScale, Is.EqualTo(saved.LocalScale));

                data.Value = new TransformData(Vector3.up, Quaternion.identity, Vector3.one);
                var latest = new TransformData(Vector3.forward, Quaternion.Euler(90, 0, 0), new Vector3(3, 2, 1));
                data.Value = latest;
                target.localPosition = Vector3.left;
                target.localScale = Vector3.one * 4;
                yield return null;

                Assert.That(data.Value, Is.EqualTo(latest));
                Assert.That(target.localPosition, Is.EqualTo(latest.LocalPosition));
                Assert.That(Quaternion.Angle(target.localRotation, latest.LocalRotation), Is.LessThan(0.01f));
                Assert.That(target.localScale, Is.EqualTo(latest.LocalScale));

                target.localPosition = Vector3.down;
                data.ForceSet(latest);
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(latest.LocalPosition));

                target.localPosition = Vector3.down;
                yield return null;
                Assert.That(data.Value.LocalPosition, Is.EqualTo(Vector3.down));
            }
            finally
            {
                Object.Destroy(sceneObject);
            }
        }

        [UnityTest]
        public IEnumerator TransformUnbindAndDestructionRemoveTheirSubscriptions()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var initial = new TransformData(Vector3.zero, Quaternion.identity, Vector3.one);
            var data = environment.GetValue("game", "pose", initial);
            var binding = environment.GetTransformBinding("game", "pose");
            var sceneObject = new GameObject("bound object");
            try
            {
                var cleared = 0;
                data.OnSubscriptionsCleared += () => cleared++;
                binding.Bind(sceneObject.transform);
                yield return null;

                binding.Unbind(sceneObject.transform);
                binding.Unbind(sceneObject.transform);
                Assert.That(cleared, Is.EqualTo(1));

                sceneObject.transform.localPosition = Vector3.left;
                data.Value = new TransformData(Vector3.up, Quaternion.identity, Vector3.one);
                yield return null;
                Assert.That(data.Value.LocalPosition, Is.EqualTo(Vector3.up));
                Assert.That(sceneObject.transform.localPosition, Is.EqualTo(Vector3.left));

                binding.Bind(sceneObject.transform);
                Object.Destroy(sceneObject);
                yield return null;
                Assert.That(cleared, Is.EqualTo(2));
            }
            finally
            {
                Object.Destroy(sceneObject);
            }
        }

        [UnityTest]
        public IEnumerator TransformReactivationAppliesStoredDataAndRemovalPausesSync()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var initial = new TransformData(Vector3.right, Quaternion.identity, Vector3.one);
            var data = environment.GetValue("game", "pose", initial);
            var sceneObject = new GameObject("bound object");
            sceneObject.SetActive(false);
            try
            {
                var target = sceneObject.transform;
                environment.GetTransformBinding("game", "pose").Bind(target);
                target.localPosition = Vector3.left;
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(Vector3.left));

                sceneObject.SetActive(true);
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(initial.LocalPosition));

                var cleared = 0;
                data.OnSubscriptionsCleared += () => cleared++;
                sceneObject.SetActive(false);
                Assert.That(cleared, Is.EqualTo(1));
                var changed = new TransformData(Vector3.up, Quaternion.identity, Vector3.one);
                data.Value = changed;
                sceneObject.SetActive(true);
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(changed.LocalPosition));

                Assert.That(environment.RemoveValue<TransformData>("game", "pose"), Is.True);
                target.localPosition = Vector3.back;
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(Vector3.back));
                Assert.That(environment.TryGetValue<TransformData>("game", "pose", out _), Is.False);

                var restored = new TransformData(Vector3.forward, Quaternion.identity, Vector3.one);
                environment.GetValue("game", "pose", restored);
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(restored.LocalPosition));
            }
            finally
            {
                Object.Destroy(sceneObject);
            }
        }

        [UnityTest]
        public IEnumerator TransformAppliesLoadedAndBatchedDataBeforeSceneChanges()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"dragondata-{Guid.NewGuid():N}");
            var environment = new DragonDataEnvironment(directory);
            var archived = new TransformData(Vector3.right, Quaternion.identity, Vector3.one);
            var data = environment.GetValue("game", "pose", archived);
            environment.Save("game", "archive");
            data.Value = new TransformData(Vector3.up, Quaternion.identity, Vector3.one);
            var sceneObject = new GameObject("bound object");
            try
            {
                var target = sceneObject.transform;
                environment.GetTransformBinding("game", "pose").Bind(target);
                yield return null;

                target.localPosition = Vector3.left;
                environment.Load("game", "archive");
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(archived.LocalPosition));

                using var batch = environment.BeginBatch();
                var staged = new TransformData(Vector3.forward, Quaternion.identity, Vector3.one);
                batch.Set(data, staged);
                target.localPosition = Vector3.down;
                yield return null;
                Assert.That(data.Value, Is.EqualTo(archived));
                Assert.That(target.localPosition, Is.EqualTo(Vector3.down));

                batch.Commit();
                yield return null;
                Assert.That(target.localPosition, Is.EqualTo(staged.LocalPosition));
            }
            finally
            {
                Object.Destroy(sceneObject);
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
        }

        [UnityTest]
        public IEnumerator BindingAMissingEntryDuringABatchSeedsItAfterTheBatchCloses()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var sceneObject = new GameObject("bound object");
            try
            {
                using var batch = environment.BeginBatch();
                var binding = environment.GetTransformBinding("game", "pose");
                binding.Bind(sceneObject.transform);

                sceneObject.transform.localPosition = Vector3.left;
                yield return null;
                Assert.That(environment.TryGetValue<TransformData>("game", "pose", out _), Is.False);

                batch.Dispose();
                yield return null;
                Assert.That(environment.TryGetValue<TransformData>("game", "pose", out var seeded), Is.True);
                Assert.That(seeded.LocalPosition, Is.EqualTo(Vector3.left));
            }
            finally
            {
                Object.Destroy(sceneObject);
            }
        }

        [UnityTest]
        public IEnumerator RigidbodySamplesVelocityAndAccelerationAndAppliesData()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var binding = environment.GetRigidbodyBinding("game", "body");
            var sceneObject = new GameObject("bound body");
            var simulationMode = Physics.simulationMode;
            Physics.simulationMode = SimulationMode.Script;
            try
            {
                var body = sceneObject.AddComponent<Rigidbody>();
                body.useGravity = false;
                body.mass = 2;
                binding.Bind(body);
                yield return null;
                Assert.That(binding.Value.Mass, Is.EqualTo(2));

                var data = environment.GetValue<RigidbodyData>("game", "body");
                RigidbodyData sampled = default;
                data.Bind(value =>
                {
                    if (value.Acceleration.x > 0)
                        sampled = value;
                }, callImmediately: false);
                yield return new WaitForFixedUpdate();
                var velocity = Vector3.right * 2;
                body.linearVelocity = velocity;
                body.angularVelocity = Vector3.up;
                body.mass = 4;
                yield return null;
                yield return null;

                Assert.That(sampled.Mass, Is.EqualTo(4));
                Assert.That(sampled.LinearVelocity, Is.EqualTo(velocity));
                Assert.That(sampled.AngularVelocity, Is.EqualTo(Vector3.up));
                Assert.That(sampled.Acceleration.x, Is.GreaterThan(0));
                Assert.That(sampled.AngularAcceleration.y, Is.EqualTo(sampled.Acceleration.x / 2).Within(0.001f));

                var configured = binding.Value;
                configured.Mass = 7;
                configured.LinearVelocity = Vector3.forward;
                configured.AngularVelocity = Vector3.right;
                configured.Position = Vector3.up * 3;
                body.mass = 9;
                binding.Value = configured;
                yield return null;

                var observed = RigidbodyData.Capture(body);
                Assert.That(observed.Mass, Is.EqualTo(configured.Mass));
                Assert.That(observed.LinearVelocity, Is.EqualTo(configured.LinearVelocity));
                Assert.That(observed.AngularVelocity, Is.EqualTo(configured.AngularVelocity));
                Assert.That(observed.Position, Is.EqualTo(configured.Position));
            }
            finally
            {
                Physics.simulationMode = simulationMode;
                Object.Destroy(sceneObject);
            }
        }

        [UnityTest]
        public IEnumerator KinematicRigidbodyIgnoresVelocityWritesAndUnsubscribesWhenTheBodyIsDestroyed()
        {
            var environment = new DragonDataEnvironment(Path.GetTempPath());
            var sceneObject = new GameObject("bound body");
            try
            {
                var body = sceneObject.AddComponent<Rigidbody>();
                body.isKinematic = true;
                var configured = RigidbodyData.Capture(body);
                configured.Mass = 3;
                configured.LinearVelocity = Vector3.right;
                configured.AngularVelocity = Vector3.up;
                var data = environment.GetValue("game", "body", configured);
                var cleared = 0;
                data.OnSubscriptionsCleared += () => cleared++;
                environment.GetRigidbodyBinding("game", "body").Bind(body);
                yield return null;

                Assert.That(body.mass, Is.EqualTo(configured.Mass));
                Assert.That(body.linearVelocity, Is.EqualTo(Vector3.zero));
                Assert.That(body.angularVelocity, Is.EqualTo(Vector3.zero));
                Assert.That(data.Value.LinearVelocity, Is.EqualTo(configured.LinearVelocity));

                Object.Destroy(body);
                yield return null;
                yield return null;
                Assert.That(cleared, Is.EqualTo(1));
                Assert.That(sceneObject, Is.Not.Null);
            }
            finally
            {
                Object.Destroy(sceneObject);
            }
        }
    }
}
