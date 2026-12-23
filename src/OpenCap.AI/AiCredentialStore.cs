using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using OpenCap.Core;

namespace OpenCap.AI;

public enum LegacyAiProfile { OpenCap, Development, Review, OpenCap4Development }

/// <summary>Explicit user-initiated access to credentials; implementations must not log secrets.</summary>
public interface IAiCredentialStore
{
    bool IsSupported { get; }
    string? Read(string baseUrl, CancellationToken cancellationToken = default);
    void Save(string baseUrl, string secret, CancellationToken cancellationToken = default);
    bool Delete(string baseUrl, CancellationToken cancellationToken = default);
    string? ReadLegacy(string baseUrl, LegacyAiProfile profile, CancellationToken cancellationToken = default);
}

public static class AiCredentialIdentity
{
    public static string Origin(string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || baseUrl.Length > 4096)
            throw new ArgumentException("请填写有效的 AI 服务地址。", nameof(baseUrl));
        Uri uri = new AiConnection(AiProtocol.Responses, baseUrl, "").ModelsEndpoint();
        string host = uri.IdnHost.ToLowerInvariant();
        if (host.Contains(':') && host[0] != '[') host = "[" + host + "]";
        return uri.Scheme.ToLowerInvariant() + "://" + host + (uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public static string Current(string baseUrl) => AppIdentity.CredentialPrefix + Origin(baseUrl);

    public static IReadOnlyList<string> Legacy(string baseUrl, LegacyAiProfile profile)
    {
        if (profile == LegacyAiProfile.OpenCap4Development) return [AppIdentity.DevelopmentCredentialPrefix + Origin(baseUrl)];
        string name = profile switch
        {
            LegacyAiProfile.OpenCap => "OpenCap",
            LegacyAiProfile.Development => "OpenCap Dev",
            LegacyAiProfile.Review => "OpenCap Review",
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };
        string origin = Origin(baseUrl);
        string full = baseUrl.Trim().TrimEnd('/');
        return [name + " AI " + origin, name + " AI Anthropic / Claude " + full,
            name + " AI Responses " + full, name + " AI Chat Completions " + full,
            name + " AI 本机 Ollama " + full];
    }
}

/// <summary>Uses the platform credential service, without writing plaintext files.</summary>
public sealed partial class SystemAiCredentialStore : IAiCredentialStore
{
    private const int MaximumSecretBytes = 2560;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public bool IsSupported => OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
        || (OperatingSystem.IsLinux() && LinuxCredentials.IsAvailable);

    public string? Read(string baseUrl, CancellationToken cancellationToken = default)
        => ReadNamed(AiCredentialIdentity.Current(baseUrl), legacy: false, cancellationToken);

    public string? ReadLegacy(string baseUrl, LegacyAiProfile profile, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        foreach (string id in AiCredentialIdentity.Legacy(baseUrl, profile))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 4.0 development used the current generic credential format, unlike 3.x.
            string? value = ReadNamed(id, legacy: profile != LegacyAiProfile.OpenCap4Development, cancellationToken);
            if (value is not null) return value;
        }
        return null;
    }

    public void Save(string baseUrl, string secret, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        ArgumentNullException.ThrowIfNull(secret);
        cancellationToken.ThrowIfCancellationRequested();
        secret = secret.Trim();
        if (secret.Length == 0 || secret.Contains('\0') || secret.Contains('\r') || secret.Contains('\n'))
            throw new ArgumentException("请输入有效的 API Key。", nameof(secret));
        string id = AiCredentialIdentity.Current(baseUrl);
        byte[] bytes = StrictUtf8.GetBytes(secret);
        try
        {
            if (bytes.Length > MaximumSecretBytes) throw new ArgumentException("API Key 超过系统凭据长度限制。", nameof(secret));
            if (OperatingSystem.IsMacOS()) MacKeychain.Save(id, bytes);
            else if (OperatingSystem.IsWindows()) WindowsCredentials.Save(id, bytes);
            else LinuxCredentials.Save(id, bytes, cancellationToken);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public bool Delete(string baseUrl, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        cancellationToken.ThrowIfCancellationRequested();
        string id = AiCredentialIdentity.Current(baseUrl);
        if (OperatingSystem.IsMacOS()) return MacKeychain.Delete(id);
        if (OperatingSystem.IsWindows()) return WindowsCredentials.Delete(id);
        return LinuxCredentials.Delete(id, cancellationToken);
    }

    private string? ReadNamed(string id, bool legacy, CancellationToken cancellationToken)
    {
        EnsureSupported();
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? bytes = OperatingSystem.IsMacOS() ? MacKeychain.Read(id, legacy)
            : OperatingSystem.IsWindows() ? WindowsCredentials.Read(legacy ? "zed:url=" + id : id)
            : LinuxCredentials.Read(id, legacy, cancellationToken);
        if (bytes is null) return null;
        try
        {
            if (bytes.Length == 0 || bytes.Length > MaximumSecretBytes) throw new InvalidDataException("系统凭据中的 API Key 长度无效。");
            string secret = StrictUtf8.GetString(bytes);
            if (secret.Contains('\0') || secret.Contains('\r') || secret.Contains('\n')) throw new InvalidDataException("系统凭据中的 API Key 格式无效。");
            return secret;
        }
        catch (DecoderFallbackException error) { throw new InvalidDataException("系统凭据中的 API Key 不是有效的 UTF-8。", error); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void EnsureSupported()
    {
        if (!IsSupported) throw new PlatformNotSupportedException("此平台尚未接入系统凭据库，请在窗口中临时输入 API Key。");
    }

    private static partial class MacKeychain
    {
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const int ItemNotFound = -25300;
        private const string Account = "api-key";
        private static uint Size(string value) => checked((uint)Encoding.UTF8.GetByteCount(value));

        internal static byte[]? Read(string id, bool legacy)
        {
            if (legacy) return ReadLegacy(id);
            uint length;
            IntPtr data;
            int status = FindGenericPassword(IntPtr.Zero, Size(id), id, Size(Account), Account, out length, out data, IntPtr.Zero);
            if (status == ItemNotFound) return null;
            Check(status, "读取");
            try
            {
                if (length == 0 || length > MaximumSecretBytes || data == IntPtr.Zero) throw new InvalidDataException("系统凭据中的 API Key 长度无效。");
                byte[] result = new byte[checked((int)length)];
                Marshal.Copy(data, result, 0, result.Length);
                return result;
            }
            finally { if (data != IntPtr.Zero) _ = FreeContent(IntPtr.Zero, data); }
        }

        // GPUI stored legacy items as Internet passwords keyed by the server attribute.
        // Match its SecItem query exactly, without changing the old item or its account.
        private static unsafe byte[]? ReadLegacy(string id)
        {
            byte[] name = Encoding.UTF8.GetBytes(id);
            IntPtr server;
            fixed (byte* bytes = name) server = CreateString(IntPtr.Zero, bytes, name.Length, 0x08000100, 0);
            if (server == IntPtr.Zero) throw new IOException("无法创建系统凭据查询。");
            IntPtr query = IntPtr.Zero;
            IntPtr result = IntPtr.Zero;
            try
            {
                query = CreateDictionary(IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero);
                if (query == IntPtr.Zero) throw new IOException("无法创建系统凭据查询。");
                DictionarySet(query, Exports.Class, Exports.InternetPassword);
                DictionarySet(query, Exports.Server, server);
                DictionarySet(query, Exports.ReturnData, Exports.True);
                int status = CopyMatching(query, out result);
                if (status == ItemNotFound) return null;
                Check(status, "读取旧版");
                if (result == IntPtr.Zero || TypeId(result) != DataTypeId()) throw new InvalidDataException("旧版系统凭据格式无效。");
                nint length = DataLength(result);
                IntPtr data = DataBytes(result);
                if (length <= 0 || length > MaximumSecretBytes || data == IntPtr.Zero) throw new InvalidDataException("系统凭据中的 API Key 长度无效。");
                byte[] secret = new byte[checked((int)length)];
                Marshal.Copy(data, secret, 0, secret.Length);
                return secret;
            }
            finally
            {
                if (result != IntPtr.Zero) Release(result);
                if (query != IntPtr.Zero) Release(query);
                Release(server);
            }
        }

        internal static unsafe void Save(string id, byte[] secret)
        {
            int status = FindGenericItem(IntPtr.Zero, Size(id), id, Size(Account), Account, IntPtr.Zero, IntPtr.Zero, out IntPtr item);
            fixed (byte* bytes = secret)
            {
                if (status == ItemNotFound)
                {
                    Check(AddGenericPassword(IntPtr.Zero, Size(id), id, Size(Account), Account, (uint)secret.Length, bytes, IntPtr.Zero), "保存");
                    return;
                }
                Check(status, "查找");
                if (item == IntPtr.Zero) throw new InvalidDataException("系统凭据库未返回项目。");
                try { Check(ModifyItem(item, IntPtr.Zero, (uint)secret.Length, bytes), "更新"); }
                finally { Release(item); }
            }
        }

        internal static bool Delete(string id)
        {
            int status = FindGenericItem(IntPtr.Zero, Size(id), id, Size(Account), Account, IntPtr.Zero, IntPtr.Zero, out IntPtr item);
            if (status == ItemNotFound) return false;
            Check(status, "查找");
            if (item == IntPtr.Zero) throw new InvalidDataException("系统凭据库未返回项目。");
            try { Check(DeleteItem(item), "删除"); return true; }
            finally { Release(item); }
        }

        private static void Check(int status, string operation)
        {
            if (status != 0) throw new IOException($"系统钥匙串{operation}失败（状态码 {status}）。");
        }

        [LibraryImport(Security, EntryPoint = "SecKeychainFindGenericPassword", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int FindGenericPassword(IntPtr keychain, uint serviceLength, string service, uint accountLength, string account, out uint length, out IntPtr data, IntPtr item);
        [LibraryImport(Security, EntryPoint = "SecKeychainFindGenericPassword", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int FindGenericItem(IntPtr keychain, uint serviceLength, string service, uint accountLength, string account, IntPtr length, IntPtr data, out IntPtr item);
        [LibraryImport(Security, EntryPoint = "SecKeychainAddGenericPassword", StringMarshalling = StringMarshalling.Utf8)]
        private static unsafe partial int AddGenericPassword(IntPtr keychain, uint serviceLength, string service, uint accountLength, string account, uint length, byte* data, IntPtr item);
        [LibraryImport(Security, EntryPoint = "SecKeychainItemModifyAttributesAndData")]
        private static unsafe partial int ModifyItem(IntPtr item, IntPtr attributes, uint length, byte* data);
        [LibraryImport(Security, EntryPoint = "SecKeychainItemDelete")]
        private static partial int DeleteItem(IntPtr item);
        [LibraryImport(Security, EntryPoint = "SecKeychainItemFreeContent")]
        private static partial int FreeContent(IntPtr attributes, IntPtr data);
        [LibraryImport(CoreFoundation, EntryPoint = "CFRelease")]
        private static partial void Release(IntPtr value);
        [LibraryImport(Security, EntryPoint = "SecItemCopyMatching")]
        private static partial int CopyMatching(IntPtr query, out IntPtr result);
        [LibraryImport(CoreFoundation, EntryPoint = "CFStringCreateWithBytes")]
        private static unsafe partial IntPtr CreateString(IntPtr allocator, byte* bytes, nint length, uint encoding, byte external);
        [LibraryImport(CoreFoundation, EntryPoint = "CFDictionaryCreateMutable")]
        private static partial IntPtr CreateDictionary(IntPtr allocator, nint capacity, IntPtr keyCallbacks, IntPtr valueCallbacks);
        [LibraryImport(CoreFoundation, EntryPoint = "CFDictionarySetValue")]
        private static partial void DictionarySet(IntPtr dictionary, IntPtr key, IntPtr value);
        [LibraryImport(CoreFoundation, EntryPoint = "CFGetTypeID")]
        private static partial nuint TypeId(IntPtr value);
        [LibraryImport(CoreFoundation, EntryPoint = "CFDataGetTypeID")]
        private static partial nuint DataTypeId();
        [LibraryImport(CoreFoundation, EntryPoint = "CFDataGetLength")]
        private static partial nint DataLength(IntPtr data);
        [LibraryImport(CoreFoundation, EntryPoint = "CFDataGetBytePtr")]
        private static partial IntPtr DataBytes(IntPtr data);

        private static class Exports
        {
            private static readonly IntPtr SecurityHandle = NativeLibrary.Load(Security);
            private static readonly IntPtr CoreHandle = NativeLibrary.Load(CoreFoundation);
            internal static readonly IntPtr Class = Read(SecurityHandle, "kSecClass");
            internal static readonly IntPtr InternetPassword = Read(SecurityHandle, "kSecClassInternetPassword");
            internal static readonly IntPtr Server = Read(SecurityHandle, "kSecAttrServer");
            internal static readonly IntPtr ReturnData = Read(SecurityHandle, "kSecReturnData");
            internal static readonly IntPtr True = Read(CoreHandle, "kCFBooleanTrue");

            private static IntPtr Read(IntPtr library, string name)
            {
                IntPtr value = Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
                return value != IntPtr.Zero ? value : throw new IOException("系统凭据库常量不可用。");
            }
        }
    }

    private static partial class WindowsCredentials
    {
        private const int NotFound = 1168;
        private const uint Generic = 1;
        private const uint LocalMachine = 2;
        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime { public uint Low; public uint High; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Credential
        {
            public uint Flags;
            public uint Type;
            public IntPtr TargetName;
            public IntPtr Comment;
            public FileTime LastWritten;
            public uint BlobSize;
            public IntPtr Blob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public IntPtr TargetAlias;
            public IntPtr UserName;
        }

        internal static byte[]? Read(string id)
        {
            if (!CredRead(id, Generic, 0, out IntPtr pointer))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == NotFound) return null;
                throw new Win32Exception(error, "读取系统凭据失败。");
            }
            try
            {
                if (pointer == IntPtr.Zero) throw new InvalidDataException("系统凭据库未返回项目。");
                Credential item = Marshal.PtrToStructure<Credential>(pointer);
                if (item.BlobSize == 0 || item.BlobSize > MaximumSecretBytes || item.Blob == IntPtr.Zero)
                    throw new InvalidDataException("系统凭据中的 API Key 长度无效。");
                byte[] result = new byte[checked((int)item.BlobSize)];
                Marshal.Copy(item.Blob, result, 0, result.Length);
                return result;
            }
            finally { if (pointer != IntPtr.Zero) CredFree(pointer); }
        }

        internal static unsafe void Save(string id, byte[] secret)
        {
            fixed (char* target = id)
            fixed (char* account = "api-key")
            fixed (byte* blob = secret)
            {
                var item = new Credential { Type = Generic, TargetName = (IntPtr)target, UserName = (IntPtr)account,
                    BlobSize = (uint)secret.Length, Blob = (IntPtr)blob, Persist = LocalMachine };
                if (!CredWrite(ref item, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "保存系统凭据失败。");
            }
        }

        internal static bool Delete(string id)
        {
            if (CredDelete(id, Generic, 0)) return true;
            int error = Marshal.GetLastPInvokeError();
            if (error == NotFound) return false;
            throw new Win32Exception(error, "删除系统凭据失败。");
        }

        [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CredRead(string target, uint type, uint flags, out IntPtr credential);
        [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CredWrite(ref Credential credential, uint flags);
        [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CredDelete(string target, uint type, uint flags);
        [LibraryImport("advapi32.dll", EntryPoint = "CredFree")]
        private static partial void CredFree(IntPtr credential);
    }
}
