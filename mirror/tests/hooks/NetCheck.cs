// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading;
using FlyingWormConsole3.LiteNetLib;
using HarmonyLib;

/// <summary>The mod's connection between two ends on this PC, in the game's own runtime and with the game's network library.</summary>
internal static partial class PackCheck
{
    private static void Net()
    {
        Assembly lib = typeof(NetManager).Assembly;
        object done = Mod("LostAckFix").GetMethod("Apply", Any).Invoke(null, new object[] { new Harmony("x2coop.check.net") });
        Check("the network library can be patched", (bool)done, "Apply said no");

        Type wire = Mod("NetTransport");
        object host = Activator.CreateInstance(wire), guest = Activator.CreateInstance(wire);
        MethodInfo poll = wire.GetMethod("PollEvents"), take = wire.GetMethod("TryDequeue");
        // Battle() catches what would be sent. Here it has to go out.
        new Harmony("x2coop.check.net").Unpatch(wire.GetMethods(Any).First(m => m.Name == "Send" && m.GetParameters().Length == 6), HarmonyPatchType.Prefix);
        MethodInfo send = wire.GetMethods().First(m => m.Name == "Send" && m.GetParameters().Length == 3);
        Func<object, string, byte[]> wait = (end, kind) =>
        {
            for (int i = 0; i < 500; i++)
            {
                poll.Invoke(host, null);
                poll.Invoke(guest, null);
                var a = new object[1];
                while ((bool)take.Invoke(end, a))
                {
                    if (Of(a[0], "Kind").ToString() == kind) { return (byte[])Of(a[0], "Data") ?? new byte[0]; }
                }
                Thread.Sleep(10);
            }
            return null;
        };
        try
        {
            bool up = Enumerable.Range(0, 5).Any(i => (bool)wire.GetMethod("StartHost").Invoke(host, new object[] { 27990 + i }));
            int port = (int)wire.GetProperty("LocalPort").GetValue(host, null);
            int peer = (int)wire.GetMethod("Connect").Invoke(guest, new object[] { "localhost", port });
            Check("a PC name is dialled", up && peer >= 0 && wait(guest, "Connected") != null, "port " + port + ", peer " + peer);
            Check("the host sees the guest", wait(host, "Connected") != null, "no guest");
            int toGuest = ((int[])wire.GetProperty("PeerIds").GetValue(host, null)).FirstOrDefault();

            // The largest message there is, which does not get smaller: 1 MB + 2 KB in more than a thousand parts.
            var big = new byte[(int)See("Protocol", "MaxMessageSize")];
            new Random(5).NextBytes(big);
            big[0] = 1;
            send.Invoke(host, new object[] { toGuest, big, DeliveryMethod.ReliableOrdered });
            byte[] got = wait(guest, "Message");
            Check("the largest message arrives whole", got != null && got.SequenceEqual(big), got == null ? "nothing" : got.Length + " bytes");

            // Zipped on the way: small on the wire, far more than a guest may send.
            var bomb = new byte[big.Length];
            bomb[0] = 1;
            send.Invoke(guest, new object[] { peer, bomb, DeliveryMethod.ReliableOrdered });
            var after = new byte[] { 1, 2, 3 };
            send.Invoke(guest, new object[] { peer, after, DeliveryMethod.ReliableOrdered });
            got = wait(host, "Message");
            Check("the host drops a message that unpacks to too much, and takes the next", got != null && got.SequenceEqual(after), got == null ? "nothing" : got.Length + " bytes");

            // A first part that claims 65535 of them.
            object link = ((IDictionary)Of(guest, "_peers")).Values.Cast<object>().First();
            var open = (ICollection)Of(link, "_holdedFragments");
            MethodInfo add = AccessTools.Method(typeof(NetPeer), "AddReliablePacket");
            Func<ushort, ushort, object> part = (id, total) =>
            {
                object p = lib.GetType("FlyingWormConsole3.LiteNetLib.NetPacket").GetConstructor(new[] { typeof(int) }).Invoke(new object[] { 20 });
                var raw = (byte[])Of(p, "RawData");
                raw[0] = 0x81;
                BitConverter.GetBytes(id).CopyTo(raw, 4);
                BitConverter.GetBytes(total).CopyTo(raw, 8);
                return p;
            };
            object way = add.GetParameters()[0].ParameterType.IsEnum ? (object)DeliveryMethod.ReliableOrdered : null;
            int before = open.Count;
            add.Invoke(link, new[] { way, part(900, 65535) });
            Check("a part of an impossible message takes no memory", open.Count == before, "open " + before + " -> " + open.Count);
            for (ushort i = 0; i < 200; i++) { add.Invoke(link, new[] { way, part((ushort)(1000 + i), 1000) }); }
            Check("only so many split messages are open at once", open.Count > before && open.Count <= 65, "open " + open.Count);
        }
        finally
        {
            wire.GetMethod("Stop").Invoke(guest, null);
            wire.GetMethod("Stop").Invoke(host, null);
        }
    }
}
