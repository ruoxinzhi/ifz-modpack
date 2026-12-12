using System;

internal static class IdentityRuntimeProbe
{
    public static int Main()
    {
        int failures = 0;
        try
        {
            Console.WriteLine("Unity Mono CLR: " + Environment.Version);
            IdentityCredentialRegressionTests.Run(delegate(string name, bool passed, string detail) {
                Console.WriteLine((passed ? "PASS " : "FAIL ") + name + " | " + detail);
                if (!passed) failures++;
            });
        }
        catch (Exception e)
        {
            Console.WriteLine("FAIL credential runtime: " + e.GetType().Name + ": " + e.Message);
            failures++;
        }
        Console.WriteLine("MONO IDENTITY: " + (failures == 0 ? "PASS" : "FAIL") + " (" + failures + " failures)");
        return failures == 0 ? 0 : 1;
    }
}
