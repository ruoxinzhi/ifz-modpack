using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace IFZ.ModPack
{
    internal sealed class NetIdentityProof
    {
        public string PublicKey;
        public string Signature;
    }

    /// <summary>Local per-world signing credentials. Only the public key crosses the wire.</summary>
    public static class NetIdentity
    {
        private const int KeyBits = 2048;
        private const int MaxCredentialBytes = 16384;
        private static readonly object Gate = new object();

        private sealed class Credential
        {
            public int Version = 1;
            public string World;
            public PrivateParameters Parameters;
        }

        // RSAParameters marks private fields NonSerialized on Unity Mono/net472.
        // Own the v1 JSON shape so the same private key survives every runtime.
        private sealed class PrivateParameters
        {
            public byte[] Modulus, Exponent, D, P, Q, DP, DQ, InverseQ;

            public static PrivateParameters From(RSAParameters p)
            {
                return new PrivateParameters { Modulus = p.Modulus, Exponent = p.Exponent,
                    D = p.D, P = p.P, Q = p.Q, DP = p.DP, DQ = p.DQ, InverseQ = p.InverseQ };
            }

            public RSAParameters Export()
            {
                return new RSAParameters { Modulus = Modulus, Exponent = Exponent,
                    D = D, P = P, Q = Q, DP = DP, DQ = DQ, InverseQ = InverseQ };
            }

            [JsonIgnore]
            public bool IsUnusableMonoArtifact
            {
                get { return Modulus != null && Modulus.Length == 128 && Exponent != null
                    && Exponent.Length == 3 && Exponent[0] == 1 && Exponent[1] == 0 && Exponent[2] == 1
                    && D == null && P == null && Q == null && DP == null && DQ == null && InverseQ == null; }
            }
        }

        public static string DefaultDirectory
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IFZ.ModPack"); }
        }

        private static void ValidateContext(string world, string room, string nonce)
        {
            if (string.IsNullOrEmpty(world) || world.Length > 256 || room == null || room.Length > 256
                || nonce == null || nonce.Length > 256) throw new InvalidDataException("invalid identity context");
        }

        private static string CredentialPath(string directory, string world)
        {
            ValidateContext(world, "", "");
            if (string.IsNullOrEmpty(directory)) throw new InvalidDataException("identity directory unavailable");
            byte[] digest;
            using (SHA256 sha = SHA256.Create()) digest = sha.ComputeHash(Encoding.UTF8.GetBytes(world));
            var name = new StringBuilder(64);
            foreach (byte b in digest) name.Append(b.ToString("x2"));
            return Path.Combine(directory, "identities", name + ".json");
        }

        private static RSA Load(string directory, string world)
        {
            string path = CredentialPath(directory, world);
            lock (Gate)
            {
                if (File.Exists(path))
                {
                    byte[] existing;
                    Credential saved = ReadCredential(path, world, out existing);
                    if (!saved.Parameters.IsUnusableMonoArtifact) return OpenPrivate(saved);
                    // The old Mono writer saved only a 1024-bit public key. Protocol 7
                    // could never admit it; retain the artifact before creating a key.
                    File.Move(path, path + ".unusable-" + Guid.NewGuid().ToString("N") + ".bak");
                }
                using (var fresh = new RSACryptoServiceProvider(KeyBits))
                {
                    fresh.PersistKeyInCsp = false;
                    if (fresh.KeySize != KeyBits) throw new CryptographicException("identity key generation strength mismatch");
                    var saved = new Credential { World = world, Parameters = PrivateParameters.From(fresh.ExportParameters(true)) };
                    WriteCredential(path, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(saved)));
                }
                byte[] bytes;
                return OpenPrivate(ReadCredential(path, world, out bytes));
            }
        }

        private static Credential ReadCredential(string path, string world, out byte[] bytes)
        {
            if (new FileInfo(path).Length > MaxCredentialBytes) throw new InvalidDataException("identity credential too large");
            bytes = File.ReadAllBytes(path);
            if (bytes.Length > MaxCredentialBytes) throw new InvalidDataException("identity credential too large");
            using (var reader = new StreamReader(new MemoryStream(bytes, false), Encoding.UTF8, true))
            {
                Credential saved = JsonConvert.DeserializeObject<Credential>(reader.ReadToEnd());
                if (saved == null || saved.Version != 1 || saved.World != world || saved.Parameters == null)
                    throw new InvalidDataException("invalid saved identity");
                return saved;
            }
        }

        private static RSA OpenPrivate(Credential saved)
        {
            PrivateParameters p = saved.Parameters;
            if (p.D == null || p.P == null || p.Q == null || p.DP == null || p.DQ == null || p.InverseQ == null
                || p.Modulus == null || p.Modulus.Length != KeyBits / 8 || p.Exponent == null)
                throw new InvalidDataException("invalid saved identity");
            RSA rsa = RSA.Create();
            try
            {
                rsa.ImportParameters(p.Export());
                if (rsa.KeySize != KeyBits) throw new InvalidDataException("invalid saved identity strength");
                return rsa;
            }
            catch { rsa.Dispose(); throw; }
        }

        private static void WriteCredential(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                try { File.Move(temporary, path); }
                catch (IOException) { if (!File.Exists(path)) throw; }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        /// <summary>Keep the proved key when upgrading from installation-scoped storage.</summary>
        public static void ImportLegacy(string directory, string legacyDirectory, string world)
        {
            string path = CredentialPath(directory, world);
            string legacy = CredentialPath(legacyDirectory, world);
            lock (Gate)
            {
                if (File.Exists(path) || string.Equals(Path.GetFullPath(path), Path.GetFullPath(legacy), StringComparison.OrdinalIgnoreCase)
                    || !File.Exists(legacy)) return;
                byte[] bytes;
                Credential saved = ReadCredential(legacy, world, out bytes);
                if (saved.Parameters.IsUnusableMonoArtifact) return;
                using (RSA rsa = OpenPrivate(saved))
                    WriteCredential(path, bytes);
            }
        }

        private static string EncodePublic(RSA rsa)
        {
            RSAParameters p = rsa.ExportParameters(false);
            using (var memory = new MemoryStream())
            using (var writer = new BinaryWriter(memory))
            {
                writer.Write((byte)1); writer.Write(p.Modulus.Length); writer.Write(p.Modulus);
                writer.Write(p.Exponent.Length); writer.Write(p.Exponent);
                return Convert.ToBase64String(memory.ToArray());
            }
        }

        private static RSA DecodePublic(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > 512) throw new InvalidDataException("invalid public identity");
            byte[] bytes = Convert.FromBase64String(key);
            RSAParameters p = new RSAParameters();
            using (var memory = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(memory))
            {
                if (reader.ReadByte() != 1 || reader.ReadInt32() != KeyBits / 8) throw new InvalidDataException("invalid public identity");
                p.Modulus = reader.ReadBytes(KeyBits / 8);
                int exponent = reader.ReadInt32();
                if (exponent < 1 || exponent > 8) throw new InvalidDataException("invalid public exponent");
                p.Exponent = reader.ReadBytes(exponent);
                if (p.Modulus.Length != KeyBits / 8 || p.Exponent.Length != exponent || memory.Position != memory.Length)
                    throw new InvalidDataException("truncated public identity");
            }
            RSA rsa = RSA.Create();
            try
            {
                rsa.ImportParameters(p);
                if (rsa.KeySize != KeyBits || EncodePublic(rsa) != key) throw new InvalidDataException("noncanonical public identity");
                return rsa;
            }
            catch { rsa.Dispose(); throw; }
        }

        public static bool IsPublicKey(string key)
        {
            try { using (RSA rsa = DecodePublic(key)) return true; }
            catch (Exception) { return false; }
        }

        public static string PublicKey(string directory, string world)
        { using (RSA rsa = Load(directory, world)) return EncodePublic(rsa); }

        private static byte[] Context(string world, string room, string nonce, string key, string claim)
        {
            ValidateContext(world, room, nonce);
            if (claim == null || claim.Length > 512) throw new InvalidDataException("invalid identity claim");
            return new NetWriter().Text("IFZ.ModPack.identity.v1").Text(world).Text(room).Text(nonce).Text(key).Text(claim).Build();
        }

        public static string Sign(string directory, string world, string room, string nonce)
        { return SignClaim(directory, world, room, nonce, ""); }

        public static string SignClaim(string directory, string world, string room, string nonce, string claim)
        {
            using (RSA rsa = Load(directory, world))
                return SignClaim(rsa, world, room, nonce, claim);
        }

        internal static NetIdentityProof CreateProof(string directory, string legacyDirectory,
            string world, string room, string nonce, string claim)
        {
            if (!string.IsNullOrEmpty(legacyDirectory))
                ImportLegacy(directory, legacyDirectory, world);
            using (RSA rsa = Load(directory, world))
            {
                string key = EncodePublic(rsa);
                return new NetIdentityProof
                {
                    PublicKey = key,
                    Signature = SignClaim(rsa, world, room, nonce, claim)
                };
            }
        }

        private static string SignClaim(RSA rsa, string world, string room, string nonce, string claim)
        {
            byte[] data = Context(world, room, nonce, EncodePublic(rsa), claim);
            return Convert.ToBase64String(rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }

        public static bool Verify(string key, string world, string room, string nonce, string proof)
        { return VerifyClaim(key, world, room, nonce, "", proof); }

        public static bool VerifyClaim(string key, string world, string room, string nonce, string claim, string proof)
        {
            try
            {
                if (string.IsNullOrEmpty(proof) || proof.Length > 512) return false;
                byte[] signature = Convert.FromBase64String(proof);
                if (signature.Length != KeyBits / 8) return false;
                using (RSA rsa = DecodePublic(key))
                    return rsa.VerifyData(Context(world, room, nonce, key, claim), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            catch (Exception) { return false; }
        }

        public static string Nonce()
        {
            byte[] bytes = new byte[32];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes);
        }

        public static bool IsNonce(string nonce)
        {
            try
            {
                if (nonce == null || nonce.Length != 44) return false;
                byte[] bytes = Convert.FromBase64String(nonce);
                return bytes.Length == 32 && Convert.ToBase64String(bytes) == nonce;
            }
            catch (FormatException) { return false; }
        }
    }
}
