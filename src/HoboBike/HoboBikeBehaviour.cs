using System;
using UnityEngine;

namespace HoboBike
{
    /// <summary>
    /// Razor-thin IL2CPP MonoBehaviour shell with ONLY Unity lifecycle methods (Awake/Update/LateUpdate/OnDestroy).
    /// All managed C# logic lives inside HoboBikeRuntime so Il2CppInterop emits ZERO warnings and ZERO errors.
    /// </summary>
    public sealed class HoboBikeBehaviour : MonoBehaviour
    {
        public HoboBikeBehaviour(IntPtr ptr) : base(ptr) { }

        private HoboBikeRuntime? _runtime;

        private void Awake()
        {
            _runtime = new HoboBikeRuntime();
            _runtime.Initialize();
        }

        private void Update()
        {
            _runtime?.TickUpdate();
        }

        private void LateUpdate()
        {
            _runtime?.TickLateUpdate();
        }

        private void OnDestroy()
        {
            _runtime?.Shutdown();
            _runtime = null;
        }
    }
}
