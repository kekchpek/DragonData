using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kekchpek.DragonData
{
    /// <summary>Runs all DragonData component bindings on this GameObject.</summary>
    [AddComponentMenu("")]
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(10000)]
    public sealed class DragonDataSynchronizer : MonoBehaviour
    {
        private readonly List<UnityValueBinding> bindings = new List<UnityValueBinding>(2);
        private int bindingCount;
        private int dispatchDepth;
        private bool destroying;

        internal static void Bind<TTarget, TData>(TTarget target, in Mutable<TData> entry,
            Func<DragonDataSynchronizer, TTarget, Subcontainer<TData>, string, UnityValueBinding<TTarget, TData>> create)
            where TTarget : Component
            where TData : unmanaged, IEquatable<TData>
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            var subcontainer = entry.Subcontainer;
            var gameObject = target.gameObject;
            if (!gameObject.TryGetComponent<DragonDataSynchronizer>(out var synchronizer))
            {
                synchronizer = gameObject.AddComponent<DragonDataSynchronizer>();
                synchronizer.hideFlags = HideFlags.DontSaveInEditor | HideFlags.DontSaveInBuild;
            }
            if (synchronizer.destroying)
                throw new InvalidOperationException("The DragonData synchronizer is being destroyed.");

            if (synchronizer.Find(target, subcontainer, entry.Name) != null)
                return;

            var binding = create(synchronizer, target, subcontainer, entry.Name);
            synchronizer.bindings.Add(binding);
            synchronizer.bindingCount++;
            try
            {
                binding.Initialize();
            }
            catch
            {
                binding.Detach();
                throw;
            }
        }

        internal static void Unbind<TTarget, TData>(TTarget target, in Mutable<TData> entry)
            where TTarget : Component
            where TData : unmanaged, IEquatable<TData>
        {
            if (target != null && target.gameObject.TryGetComponent<DragonDataSynchronizer>(out var synchronizer))
                synchronizer.Find(target, entry.Subcontainer, entry.Name)?.Detach();
        }

        private UnityValueBinding<TTarget, TData> Find<TTarget, TData>(TTarget target, Subcontainer<TData> subcontainer,
            string entryName)
            where TTarget : Component
            where TData : unmanaged, IEquatable<TData>
        {
            foreach (var binding in bindings)
                if (binding is UnityValueBinding<TTarget, TData> typed && typed.Matches(target, subcontainer, entryName))
                    return typed;
            return null;
        }

        internal void Remove(UnityValueBinding binding)
        {
            var index = bindings.IndexOf(binding);
            bindingCount--;
            if (dispatchDepth == 0)
                bindings.RemoveAt(index);
            else
                bindings[index] = null;
        }

        internal void RemoveIfEmptyInEditMode()
        {
            if (bindingCount == 0 && !destroying && this != null && !Application.isPlaying)
                DestroyImmediate(this);
        }

        private void OnEnable() => Dispatch(static binding => binding.Resume());

        private void OnDisable() => Dispatch(static binding => binding.Pause());

        private void OnDestroy()
        {
            destroying = true;
            Dispatch(static binding => binding.Detach());
        }

        private void LateUpdate()
        {
            dispatchDepth++;
            var count = bindings.Count;
            try
            {
                for (var i = 0; i < count; i++)
                {
                    try
                    {
                        bindings[i]?.Synchronize();
                    }
                    catch (Exception exception)
                    {
                        Debug.LogException(exception, this);
                    }
                }
            }
            finally
            {
                EndDispatch();
            }

            if (bindingCount == 0 && !destroying)
            {
                // Give other scripts in this frame a chance to replace the last binding before queueing destruction.
                destroying = true;
                Destroy(this);
            }
        }

        private void Dispatch(Action<UnityValueBinding> invoke)
        {
            dispatchDepth++;
            var count = bindings.Count;
            try
            {
                for (var i = 0; i < count; i++)
                {
                    if (bindings[i] is not { } binding)
                        continue;
                    try
                    {
                        invoke(binding);
                    }
                    catch (Exception exception)
                    {
                        Debug.LogException(exception, this);
                    }
                }
            }
            finally
            {
                EndDispatch();
            }
        }

        private void EndDispatch()
        {
            dispatchDepth--;
            // User callbacks can unbind any target during dispatch. Compact once the active pass has finished.
            if (dispatchDepth == 0 && bindingCount != bindings.Count)
                bindings.RemoveAll(static binding => binding == null);
        }
    }
}
