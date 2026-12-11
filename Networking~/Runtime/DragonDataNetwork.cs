using System;
using System.Net;
using System.Threading.Tasks;
using UnityEngine;

namespace Kekchpek.DragonData.Networking
{
    /// <summary>Starts a single network role on the environment used by the static DragonData API.</summary>
    public static class DragonDataNetwork
    {
        private static IDisposable session;
        private static Action pump;
        private static ContainerNetworkPump driver;

        /// <summary>Listens on all IPv4 interfaces. Use port zero to select an available port.</summary>
        public static DragonDataServer StartServer(int port, params string[] containers)
            => StartServer(IPAddress.Any, port, containers);

        /// <summary>Listens on an explicit IP address and serves the selected named containers.</summary>
        public static DragonDataServer StartServer(IPAddress address, int port, params string[] containers)
        {
            EnsureIdle();
            var server = new DragonDataServer(DragonData.SharedEnvironment, address, port, containers);
            Start(server, server.Pump);
            return server;
        }

        /// <summary>Starts connecting to the server. Await the client's Ready task for the initial snapshot.</summary>
        public static DragonDataClient Connect(string host, int port, params string[] containers)
        {
            EnsureIdle();
            var client = new DragonDataClient(DragonData.SharedEnvironment, host, port, containers);
            Start(client, client.Pump);
            return client;
        }

        /// <summary>Connects and applies the first authoritative snapshot during Unity play mode.</summary>
        public static async Task<DragonDataClient> ConnectAsync(string host, int port, params string[] containers)
        {
            if (!Application.isPlaying)
                throw new InvalidOperationException("Use Connect and Pump to run a DragonData client outside play mode.");
            var client = Connect(host, port, containers);
            await client.Ready;
            return client;
        }

        internal static void Release(IDisposable stopped)
        {
            if (ReferenceEquals(session, stopped))
            {
                session = null;
                pump = null;
            }
        }

        internal static void Pump() => pump?.Invoke();

        internal static void DriverStopped(ContainerNetworkPump current)
        {
            if (!ReferenceEquals(driver, current))
                return;
            driver = null;
            session?.Dispose();
        }

        private static void EnsureIdle()
        {
            if (session != null)
                throw new InvalidOperationException("A network role is already running on the shared DragonData environment.");
        }

        private static void Start(IDisposable started, Action update)
        {
            session = started;
            pump = update;
            if (!Application.isPlaying || driver != null)
                return;
            try
            {
                var host = new GameObject("DragonData Networking") { hideFlags = HideFlags.HideInHierarchy };
                UnityEngine.Object.DontDestroyOnLoad(host);
                driver = host.AddComponent<ContainerNetworkPump>();
            }
            catch
            {
                started.Dispose();
                throw;
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            session?.Dispose();
            driver = null;
        }
    }
}
