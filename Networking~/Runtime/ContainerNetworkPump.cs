using UnityEngine;

namespace Kekchpek.DragonData.Networking
{
    internal sealed class ContainerNetworkPump : MonoBehaviour
    {
        private void Update() => DragonDataNetwork.Pump();

        private void OnDestroy() => DragonDataNetwork.DriverStopped(this);
    }
}
