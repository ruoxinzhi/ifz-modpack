using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace IFZ.ModPack
{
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
            public RSAParameters Parameters;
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
                if (!File.Exists(path))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (RSA fresh = RSA.Create())
                        {
                            fresh.KeySize = KeyBits;
                            string json = JsonConvert.SerializeObject(new Credential { World = world, Parameters = fresh.ExportParameters(true) });
                            byte[] bytes = Encoding.UTF8.GetBytes(json);
                            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                        }
                        try { File.Move(temporary, path); }
                        catch (IOException) { if (!File.Exists(path)) throw; }
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
                if (new FileInfo(path).Length > MaxCredentialBytes) throw new InvalidDataException("identity credential too large");
                Credential saved = JsonConvert.DeserializeObject<Credential>(File.ReadAllText(path, Encoding.UTF8));
                if (saved == null || saved.Version != 1 || saved.World != world || saved.Parameters.D == null)
                    throw new InvalidDataException("invalid saved identity");
                RSA rsa = RSA.Create();
                try
                {
                    rsa.ImportParameters(saved.Parameters);
                    if (rsa.KeySize != KeyBits) throw new InvalidDataException("invalid saved identity strength");
                    return rsa;
                }
                catch { rsa.Dispose(); throw; }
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
            {
                byte[] data = Context(world, room, nonce, EncodePublic(rsa), claim);
                return Convert.ToBase64String(rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }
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
