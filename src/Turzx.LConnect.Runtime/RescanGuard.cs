using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using HarmonyLib;

namespace Turzx.LConnect.Runtime
{
    // Only the reviewed 2.2.1 service and SDK bridge call this code.
    internal static class RescanGuard
    {
        internal const string ServiceHash = "524547042A6C7211DBAD067D83A457BFF6A6BFCF51A30FECC510F1F5FA43598E";
        internal const string BridgeHash = "41D4CBE1D62D75B2830122EE640AF521516D0211B7664E2FF68059C8C5E7AC35";
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        private static FieldInfo stream, client, devices;
        private static PropertyInfo instance;
        private static MethodInfo close, count, request, parse;
        private static Action<string> log;
        [ThreadStatic] private static Stopwatch inspection;
        [ThreadStatic] private static bool topologyChanged;
        private const int ReadMs = 1500;
        private const int InspectionMs = 2600;

        internal static void Install(Assembly bridge, Harmony harmony, List<MethodBase> hooks, Action<string> logger)
        {
            Type t = bridge.GetType("slv3.OpenRGBController", true);
            instance = t.GetProperty("Ins", All);
            devices = t.GetField("OpenRgbDevices", All);
            stream = t.GetField("stream", All);
            client = t.GetField("client", All);
            close = t.GetMethod("CloseConnection", All);
            count = t.GetMethod("GetAllDeviceCount", All);
            request = t.GetMethod("RequestControllerData", All);
            parse = t.GetMethod("ParseControllerData", All);
            if (instance == null || devices == null || stream == null || client == null || close == null ||
                count == null || request == null || parse == null) throw new MissingMemberException(t.FullName);
            log = logger;
            foreach (string method in new[] { "Finalize", "ReceivePacket", "ResetLedNum" })
            {
                var target = t.GetMethod(method, All | BindingFlags.DeclaredOnly);
                if (target == null) throw new MissingMethodException(t.FullName, method);
                hooks.Add(target);
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(RescanGuard).GetMethod(method + "Prefix", All)));
            }
        }

        // CloseConnection clears both static fields. The reviewed finalizer blindly
        // calls Close on both, even when an earlier timeout already closed them.
        private static bool FinalizePrefix()
        {
            return stream.GetValue(null) != null && client.GetValue(null) != null;
        }

        private static int Remaining(Stopwatch clock)
        {
            long remaining = ReadMs - clock.ElapsedMilliseconds;
            if (inspection != null) remaining = Math.Min(remaining, InspectionMs - inspection.ElapsedMilliseconds);
            if (remaining <= 0) throw new TimeoutException("SDK read deadline");
            return (int)remaining;
        }

        private static void ReadFully(Stream source, byte[] buffer, Stopwatch clock)
        {
            for (int offset = 0; offset < buffer.Length;)
            {
                source.ReadTimeout = Remaining(clock);
                int n = source.Read(buffer, offset, buffer.Length - offset);
                if (n == 0) throw new EndOfStreamException();
                offset += n;
            }
        }

        // A single deadline includes fragmented headers, notifications and the response body.
        internal static byte[] ReadReply(Stream source)
        {
            var clock = Stopwatch.StartNew();
            int prior = source.ReadTimeout;
            try
            {
                var header = new byte[16];
                for (int i = 0; i < 64; i++)
                {
                    ReadFully(source, header, clock);
                    if (BitConverter.ToUInt32(header, 0) != 0x4247524f) throw new InvalidDataException("SDK magic");
                    uint command = BitConverter.ToUInt32(header, 8);
                    int length = BitConverter.ToInt32(header, 12);
                    if (length < 0 || length > 4 * 1024 * 1024) throw new InvalidDataException("SDK length");
                    var data = new byte[length];
                    ReadFully(source, data, clock);
                    if (command != 100) return data;
                    if (inspection != null) topologyChanged = true;
                }
                throw new InvalidDataException("Too many SDK notifications");
            }
            finally { source.ReadTimeout = prior; }
        }

        private static bool ReceivePacketPrefix(ref byte[] __result)
        {
            var source = stream.GetValue(null) as NetworkStream;
            __result = null;
            if (source == null) return false;
            try { __result = ReadReply(source); }
            catch (Exception e)
            {
                // Discard this connection, never read a late body as the next response.
                if (ReferenceEquals(source, stream.GetValue(null))) close.Invoke(null, null);
                log("OpenRgbReadStopped " + e.GetType().Name);
            }
            return false;
        }

        private static object Value(object obj, string key) => obj.GetType().GetProperty(key, All).GetValue(obj);
        private static int Number(object obj, string key) => Convert.ToInt32(Value(obj, key));

        // Reconnect holds lockObj. Do not use GetDevices(true) here: it overwrites the cached
        // zone lengths and can fall back to the old list when a query fails.
        private static bool Current(object owner, IList cached)
        {
            var total = (int?)count.Invoke(owner, null);
            if (!total.HasValue || total < 1 || total > 10) return false;
            var live = new Dictionary<int, object>();
            foreach (object row in cached)
            {
                if ((bool)Value(row, "IsCorsair")) continue;
                bool zone = Number(row, "Type") == 4;
                int id = Number(row, zone ? "ParentDevIndex" : "devIndex");
                if (id < 0 || id >= total || topologyChanged) return false;
                if (!live.TryGetValue(id, out object device))
                {
                    if (inspection.ElapsedMilliseconds >= InspectionMs) return false;
                    var bytes = request.Invoke(owner, new object[] { id, 5 }) as byte[];
                    if (bytes == null || topologyChanged) return false;
                    device = parse.Invoke(owner, new object[] { bytes });
                    if (device == null) return false;
                    live.Add(id, device);
                }
                if (!zone)
                {
                    if (Number(row, "Type") != Number(device, "Type") ||
                        !Equals(Value(row, "Name"), Value(device, "Name")) ||
                        !Equals(Value(row, "Location"), Value(device, "Location"))) return false;
                    continue;
                }

                var zones = (IList)Value(device, "Zones");
                int z = Number(row, "ZoneIndex");
                if (Number(device, "Type") != 0 || z < 0 || z >= zones.Count ||
                    !Equals(Value(row, "Name"), Value(zones[z], "ZoneName"))) return false;
                var oldZone = ((IList)Value(row, "Zones"))[0];
                if (Number(oldZone, "ZoneLedsMin") != Number(zones[z], "ZoneLedsMin") ||
                    Number(oldZone, "ZoneLedsMax") != Number(zones[z], "ZoneLedsMax")) return false;
            }
            return live.Count == total && !topologyChanged && inspection.ElapsedMilliseconds < InspectionMs;
        }

        private static bool ResetLedNumPrefix(ref bool __result)
        {
            object owner = instance.GetValue(null);
            if (owner == null) return true;
            var cached = (IList)devices.GetValue(owner);
            if (cached == null || cached.Count == 0) return true;
            inspection = Stopwatch.StartNew();
            topologyChanged = false;
            try
            {
                if (Current(owner, cached))
                {
                    log("OpenRgbLayoutConfirmed");
                    return true;
                }
            }
            catch (Exception e) { log("OpenRgbLayoutCheckFailed " + e.GetType().Name); }
            finally { inspection = null; }
            // Force the next vendor lookup to read current IDs. Do not edit a saved profile
            // or mutate a collection still being enumerated by another client.
            devices.SetValue(owner, Activator.CreateInstance(devices.FieldType));
            log("OpenRgbStaleLayoutSkipped");
            __result = false;
            return false;
        }
    }
}
