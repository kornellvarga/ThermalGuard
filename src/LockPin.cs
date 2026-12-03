using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ThermalGuard
{
    /// <summary>
    /// The glass lock's PIN (4 to 8 digits). The digits are never stored: only a salted PBKDF2-SHA256 fingerprint
    /// of them, and that sealed with Windows' DPAPI so only your Windows account on this laptop can open the file
    /// (%LOCALAPPDATA%\ThermalGuard\lock.dat). It is not your Windows PIN: Windows lets no app check that one.
    /// </summary>
    static class LockPin
    {
        const int Iterations = 100000, Size = 54;   // version, length, iterations (4), salt (16), hash (32)
        static readonly byte[] Purpose = Encoding.UTF8.GetBytes("ThermalGuard glass lock PIN");

        static string FilePath { get { return Path.Combine(Settings.Folder, "lock.dat"); } }

        public static bool Exists { get { try { return File.Exists(FilePath); } catch { return false; } } }

        /// <summary>How many digits the PIN has, or 0 when none is set or the file cannot be opened.</summary>
        public static int Length { get { var b = Open(); return b == null ? 0 : b[1]; } }

        public static bool Valid(string pin)
        {
            if (pin == null || pin.Length < 4 || pin.Length > 8) return false;
            foreach (char c in pin) if (c < '0' || c > '9') return false;
            return true;
        }

        public static void Set(string pin)
        {
            if (!Valid(pin)) throw new ArgumentException("A PIN is 4 to 8 digits.");
            var salt = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
            var b = new byte[Size];
            b[0] = 1;
            b[1] = (byte)pin.Length;
            BitConverter.GetBytes(Iterations).CopyTo(b, 2);
            salt.CopyTo(b, 6);
            Hash(pin, salt, Iterations).CopyTo(b, 22);
            byte[] box = ProtectedData.Protect(b, Purpose, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Settings.Folder);
            string tmp = FilePath + ".new";
            File.WriteAllBytes(tmp, box);
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);
        }

        /// <summary>True only for the PIN that was set. Takes about a tenth of a second on purpose.</summary>
        public static bool Check(string pin)
        {
            var b = Open();
            if (b == null || !Valid(pin) || pin.Length != b[1]) return false;
            int iterations = BitConverter.ToInt32(b, 2);
            var salt = new byte[16];
            Array.Copy(b, 6, salt, 0, 16);
            byte[] h = Hash(pin, salt, iterations);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= h[i] ^ b[22 + i];
            return diff == 0;
        }

        static byte[] Open()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                byte[] b = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Purpose, DataProtectionScope.CurrentUser);
                return b.Length == Size && b[0] == 1 && b[1] >= 4 && b[1] <= 8 ? b : null;
            }
            catch { return null; }
        }

        static byte[] Hash(string pin, byte[] salt, int iterations)
        {
            using (var k = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(pin), salt, iterations, HashAlgorithmName.SHA256))
                return k.GetBytes(32);
        }
    }
}
