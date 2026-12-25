using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Turzx.LConnect.Runtime;

namespace Turzx.LConnect.Runtime.TestHost
{
    internal static class RescanTests
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
        }
        private static byte[] Read(Stream s, int n)
        {
            byte[] b = new byte[n];
            for (int i = 0; i < n;)
            {
                int got = s.Read(b, i, n - i);
                if (got == 0) throw new EndOfStreamException();
                i += got;
            }
            return b;
        }
        private static void Set(object o, string name, object value) => o.GetType().GetProperty(name, Any).SetValue(o, value);
        private static object Get(object o, string name) => o.GetType().GetProperty(name, Any).GetValue(o);

        private static void Reply(Stream s, int id, int cmd, byte[] body)
        {
            var header = new byte[16];
            Buffer.BlockCopy(BitConverter.GetBytes(0x4247524f), 0, header, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(id), 0, header, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(cmd), 0, header, 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(body.Length), 0, header, 12, 4);
            s.Write(header, 0, 5);
            Thread.Sleep(2);
            s.Write(header, 5, 11);
            s.Write(body, 0, body.Length / 2);
            Thread.Sleep(2);
            s.Write(body, body.Length / 2, body.Length - body.Length / 2);
        }

        private static IList MakeCache(Type controller, object owner, FieldInfo field, byte[][] rows)
        {
            var parse = controller.GetMethod("ParseControllerData", Any);
            var cache = (IList)Activator.CreateInstance(field.FieldType);
            for (int i = 0; i < rows.Length; i++)
            {
                object item = parse.Invoke(owner, new object[] { rows[i] });
                Check(item != null, "fixture parse " + i);
                Set(item, "devIndex", i);
                if (i < rows.Length - 1) { cache.Add(item); continue; }
                // Mirror the service's flattened motherboard zones without calling its hardware detectors.
                Check(Convert.ToInt32(Get(item, "Type")) == 0, "last device must be a motherboard");
                var zones = (IList)Get(item, "Zones");
                for (int z = 0; z < zones.Count; z++)
                {
                    object zone = Activator.CreateInstance(item.GetType(), true);
                    Set(zone, "devIndex", cache.Count);
                    Set(zone, "Name", Get(zones[z], "ZoneName"));
                    Set(zone, "Type", Enum.ToObject(Get(item, "Type").GetType(), 4));
                    Set(zone, "ParentDevIndex", i);
                    Set(zone, "ZoneIndex", z);
                    var list = (IList)Activator.CreateInstance(zones.GetType());
                    list.Add(zones[z]);
                    Set(zone, "Zones", list);
                    cache.Add(zone);
                }
            }
            field.SetValue(owner, cache);
            return cache;
        }

        internal static void Run(string fixture)
        {
            Check(RuntimeEntryPoint.Ready, "loader unavailable");
            var bridge = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "lianli.slv3");
            Type t = bridge.GetType("slv3.OpenRGBController", true);
            object owner = Activator.CreateInstance(t, true);
            t.GetProperty("Ins", Any).SetValue(null, owner);
            FieldInfo devices = t.GetField("OpenRgbDevices", Any);
            var guard = typeof(RuntimeEntryPoint).Assembly.GetType("Turzx.LConnect.Runtime.RescanGuard", true);
            var check = guard.GetMethod("ResetLedNumPrefix", Any);
            byte[][] rows = File.ReadAllLines(fixture).Select(Convert.FromBase64String).ToArray();
            Check(rows.Length == 8, "expected eight test controllers");
            foreach (string scenario in new[] { "same", "removed", "swapped", "notify", "truncated", "silent" })
            {
                var cache = MakeCache(t, owner, devices, rows);
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    using (var client = new TcpClient())
                    {
                        client.NoDelay = true;
                        client.Connect((IPEndPoint)listener.LocalEndpoint);
                        using (var server = listener.AcceptTcpClient())
                        {
                            server.NoDelay = true;
                            server.ReceiveTimeout = 4000;
                            t.GetField("client", Any).SetValue(null, client);
                            t.GetField("stream", Any).SetValue(null, client.GetStream());
                            var responder = Task.Run(() =>
                            {
                                var remote = server.GetStream();
                                for (;;)
                                {
                                    byte[] h;
                                    try { h = Read(remote, 16); }
                                    catch (EndOfStreamException) { break; }
                                    int id = BitConverter.ToInt32(h, 4), cmd = BitConverter.ToInt32(h, 8);
                                    Check(cmd == 0 || cmd == 1, "unexpected write " + cmd);
                                    Read(remote, BitConverter.ToInt32(h, 12));
                                    if (scenario == "silent") { Thread.Sleep(1900); break; }
                                    if (scenario == "truncated") { remote.Write(h, 0, 7); server.Client.Shutdown(SocketShutdown.Send); break; }
                                    if (scenario == "notify" && cmd == 0) Reply(remote, 0, 100, new byte[0]);
                                    if (cmd == 0) Reply(remote, 0, 0, BitConverter.GetBytes(scenario == "removed" ? 7 : 8));
                                    else
                                    {
                                        Check(id >= 0 && id < (scenario == "removed" ? 7 : 8), "out-of-range request");
                                        int index = scenario == "swapped" && id == 6 ? 7 : id;
                                        Reply(remote, id, 1, rows[index]);
                                    }
                                }
                            });
                            Stopwatch watch = Stopwatch.StartNew();
                            if (scenario == "same")
                            {
                                Check((bool)check.Invoke(null, new object[] { false }), "normal path blocked");
                                Check(ReferenceEquals(devices.GetValue(owner), cache), "healthy cache replaced");
                            }
                            else
                            {
                                // Exercise the actual installed hook for all failure cases.
                                Check(!(bool)t.GetMethod("ResetLedNum", Any).Invoke(null, null), "unsafe reset allowed");
                                Check(((IList)devices.GetValue(owner)).Count == 0, "stale IDs retained");
                            }
                            watch.Stop();
                            Check(watch.ElapsedMilliseconds < 3200, "wait exceeded budget");
                            if (scenario == "silent") Check(watch.ElapsedMilliseconds >= 1100, "read did not wait");
                            client.Close();
                            Check(responder.Wait(5000), "mock still waiting");
                            Console.WriteLine("PASS: {0}, {1}ms", scenario, watch.ElapsedMilliseconds);
                        }
                    }
                }
                finally { listener.Stop(); }
            }
        }
    }
}
