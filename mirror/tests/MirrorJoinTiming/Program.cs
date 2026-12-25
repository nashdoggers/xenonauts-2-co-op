using System;

namespace X2Coop.Tests
{
    internal static class Program
    {
        private static int Main()
        {
            int n = 0;
            try
            {
                TimingCases.Run((name, ok) =>
                {
                    if (!ok) throw new InvalidOperationException(name);
                    ++n; Console.WriteLine("PASS " + name);
                });
                Console.WriteLine("PASS " + n + " deterministic timing assertions (no Unity or sockets).");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("FAIL: " + ex.Message); return 1; }
        }
    }
}
