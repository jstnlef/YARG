using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace YARG.Leaderboards
{
    internal interface ITokenStore
    {
        Task<bool> WriteAsync(string key, string token);
        Task<string> ReadAsync(string key);
        Task DeleteAsync(string key);
    }

    // All calls run off the game thread. A missing or locked credential store leaves sign-in memory-only.
    internal sealed class SystemCredentialStore : ITokenStore
    {
        public Task<bool> WriteAsync(string key, string token) =>
            Task.Run(() => Access(key, token, false) != null);
        public Task<string> ReadAsync(string key) => Task.Run(() => Access(key, null, false));
        public Task DeleteAsync(string key) => Task.Run(() => Access(key, null, true));

        private static string Access(string key, string token, bool delete)
        {
            try
            {
                return AccessPlatform(key, token, delete);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or
                NotSupportedException or NotImplementedException or Win32Exception or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

#if UNITY_EDITOR_OSX || (UNITY_STANDALONE_OSX && !UNITY_EDITOR)
        private const string SECURITY = "/System/Library/Frameworks/Security.framework/Security";
        private const string SERVICE = "YARG Leaderboards";

        [DllImport(SECURITY)]
        private static extern int SecKeychainAddGenericPassword(IntPtr keychain, int serviceLength, string service,
            int keyLength, string key, int length, string password, IntPtr result);

        [DllImport(SECURITY)]
        private static extern int SecKeychainFindGenericPassword(IntPtr keychain, int serviceLength, string service,
            int keyLength, string key, out int length, out IntPtr data, out IntPtr item);

        [DllImport(SECURITY)]
        private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);

        [DllImport(SECURITY)]
        private static extern int SecKeychainItemDelete(IntPtr item);

        [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
        private static extern void CFRelease(IntPtr item);

        private static string AccessPlatform(string key, string token, bool delete)
        {
            // Service, key and validated bearer token are ASCII.
            if (token != null)
            {
                return SecKeychainAddGenericPassword(IntPtr.Zero, SERVICE.Length, SERVICE, key.Length, key,
                    token.Length, token, IntPtr.Zero) == 0 ? token : null;
            }
            if (SecKeychainFindGenericPassword(IntPtr.Zero, SERVICE.Length, SERVICE, key.Length, key,
                out int length, out var data, out var item) != 0)
            {
                return null;
            }
            try
            {
                if (delete)
                {
                    SecKeychainItemDelete(item);
                    return null;
                }
                return Marshal.PtrToStringAnsi(data, length);
            }
            finally
            {
                SecKeychainItemFreeContent(IntPtr.Zero, data);
                CFRelease(item);
            }
        }
#elif UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private const int GENERIC = 1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Credential
        {
            public int Flags, Type;
            public string TargetName, Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int Size;
            public IntPtr Blob;
            public int Persist, AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias, UserName;
        }

        [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool CredWriteW(ref Credential credential, int flags);

        [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);

        [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool CredDeleteW(string target, int type, int flags);

        [DllImport("Advapi32.dll")]
        private static extern void CredFree(IntPtr credential);

        private static string AccessPlatform(string key, string token, bool delete)
        {
            if (delete)
            {
                CredDeleteW(key, GENERIC, 0);
                return null;
            }
            if (token != null)
            {
                var credential = new Credential
                {
                    Type = GENERIC, TargetName = key, UserName = "YARG", Persist = 2,
                    Size = token.Length, Blob = Marshal.StringToHGlobalAnsi(token)
                };
                try
                {
                    return CredWriteW(ref credential, 0) ? token : null;
                }
                finally
                {
                    Marshal.ZeroFreeGlobalAllocAnsi(credential.Blob);
                }
            }
            if (!CredReadW(key, GENERIC, 0, out var pointer))
            {
                return null;
            }
            try
            {
                var saved = Marshal.PtrToStructure<Credential>(pointer);
                return Marshal.PtrToStringAnsi(saved.Blob, saved.Size);
            }
            finally
            {
                CredFree(pointer);
            }
        }
#elif UNITY_EDITOR_LINUX || (UNITY_STANDALONE_LINUX && !UNITY_EDITOR)
        private static string AccessPlatform(string key, string token, bool delete)
        {
            // Only a generated key goes on the command line. Send the bearer token via stdin.
            string action = delete ? "clear" : token == null ? "lookup" : "store --label=YARG";
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/secret-tool", $"{action} application YARG id {key}")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(false)
            });
            process.StandardInput.Write(token);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                process.Kill();
                return null;
            }
            return process.ExitCode == 0 ? output.GetAwaiter().GetResult().TrimEnd('\n') : null;
        }
#else
        private static string AccessPlatform(string key, string token, bool delete) => null;
#endif
    }
}
