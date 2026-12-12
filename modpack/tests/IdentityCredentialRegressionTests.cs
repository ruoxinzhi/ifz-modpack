using System;
using System.IO;
using System.Security.Cryptography;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;

internal static class IdentityCredentialRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        string directory = Path.Combine(Path.GetTempPath(), "ifz-credential-contract-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string world = "credential-runtime-world";
            string key = NetIdentity.PublicKey(directory, world);
            string path = Directory.GetFiles(Path.Combine(directory, "identities"), "*.json")[0];
            string original = File.ReadAllText(path);
            JObject saved = JObject.Parse(original);
            bool complete = true;
            foreach (string name in new[] { "Modulus", "Exponent", "D", "P", "Q", "DP", "DQ", "InverseQ" })
                complete &= saved["Parameters"]?[name]?.Type == JTokenType.String;
            string proof = NetIdentity.SignClaim(directory, world, "room", "nonce", "claim");
            check("Identity credential: the saved schema contains a complete 2048-bit private key across runtimes",
                complete && Convert.FromBase64String((string)saved["Parameters"]["Modulus"]).Length == 256
                    && NetIdentity.VerifyClaim(key, world, "room", "nonce", "claim", proof), "completePrivateKey=" + complete);
            check("Identity credential: reading and signing a valid v1 file never replaces its key or bytes",
                NetIdentity.PublicKey(directory, world) == key && File.ReadAllText(path) == original, "v1 credential retained");
            LegacyImport(directory, world, key, path, original, check);

            using (var broken = new RSACryptoServiceProvider(1024))
            {
                broken.PersistKeyInCsp = false;
                RSAParameters publicOnly = broken.ExportParameters(false);
                saved["Parameters"] = new JObject {
                    ["Modulus"] = Convert.ToBase64String(publicOnly.Modulus),
                    ["Exponent"] = Convert.ToBase64String(publicOnly.Exponent)
                };
            }
            string artifact = saved.ToString();
            File.WriteAllText(path, artifact);
            bool recovered = false; string failure = "";
            try
            {
                string repairedKey = NetIdentity.PublicKey(directory, world);
                string repairedProof = NetIdentity.SignClaim(directory, world, "room", "fresh-nonce", "claim");
                recovered = NetIdentity.VerifyClaim(repairedKey, world, "room", "fresh-nonce", "claim", repairedProof);
            }
            catch (Exception e) { failure = e.GetType().Name; }
            bool preserved = false;
            foreach (string file in Directory.GetFiles(Path.Combine(directory, "identities")))
                if (file != path && File.ReadAllText(file) == artifact) preserved = true;
            check("Identity credential: a never-admissible Mono public-only artifact is preserved and repaired",
                recovered && preserved, "recovered=" + recovered + " preserved=" + preserved + " failure=" + failure);

            saved = JObject.Parse(original);
            saved["Parameters"]["D"] = null;
            string damaged = saved.ToString(); File.WriteAllText(path, damaged);
            bool refused = false;
            try { NetIdentity.PublicKey(directory, world); }
            catch (Exception) { refused = true; }
            check("Identity credential: a damaged formerly admissible private key is refused without replacement",
                refused && File.ReadAllText(path) == damaged, "a 2048-bit public key may already own a colony");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private static void LegacyImport(string legacy, string world, string key, string path, string original,
        Action<string, bool, string> check)
    {
        var import = typeof(NetIdentity).GetMethod("ImportLegacy");
        if (import == null)
        {
            check("Identity credential: moving storage preserves an existing installation credential",
                false, "legacy import unavailable");
            return;
        }
        string user = Path.Combine(legacy, "user");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            import.Invoke(null, new object[] { user, legacy, world });
            string migrated = NetIdentity.PublicKey(user, world);
            string copied = Directory.GetFiles(Path.Combine(user, "identities"), "*.json")[0];
            check("Identity credential: moving storage preserves an existing installation credential",
                migrated == key && File.ReadAllText(copied) == original && File.ReadAllText(path) == original,
                "read-only source and exact private key retained");
            File.WriteAllText(copied, "{damaged-current");
            bool refused = false;
            try { import.Invoke(null, new object[] { user, legacy, world }); NetIdentity.PublicKey(user, world); }
            catch (Exception) { refused = true; }
            check("Identity credential: an existing damaged user credential cannot fall back to another identity",
                refused && File.ReadAllText(copied) == "{damaged-current", "existing user storage owns its identity");
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }
}
