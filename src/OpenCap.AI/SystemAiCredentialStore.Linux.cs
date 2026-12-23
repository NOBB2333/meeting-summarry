using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OpenCap.AI;

public sealed partial class SystemAiCredentialStore
{
    // libsecret talks to the user's Secret Service (e.g. GNOME Keyring or KWallet).
    // All calls run on the credential worker, never on the Avalonia UI thread.
    private static partial class LinuxCredentials
    {
        private const string Secret = "libsecret-1.so.0";
        private const string Glib = "libglib-2.0.so.0";
        private const string Gio = "libgio-2.0.so.0";
        private const string GObject = "libgobject-2.0.so.0";
        private const string SchemaName = "org.opencap.AiCredential";
        private const string LegacyLabel = "zed-github-account";
        private const int SearchAllUnlockAndLoad = 2 | 4 | 8;
        private static readonly Lazy<bool> Availability = new(Probe);
        internal static bool IsAvailable => Availability.Value;

        private static bool Probe()
        {
            if (!OperatingSystem.IsLinux()) return false;
            foreach (string name in new[] { Secret, Glib, Gio, GObject })
            {
                if (!NativeLibrary.TryLoad(name, out IntPtr handle)) return false;
                NativeLibrary.Free(handle);
            }
            return true;
        }

        internal static byte[]? Read(string id, bool legacy, CancellationToken token)
        {
            using var operation = new NativeOperation(token);
            if (legacy) return ReadLegacy(id, operation);
            using var attributes = new StringTable("id", id);
            using var schema = new Schema();
            IntPtr password = Lookup(schema.Handle, attributes.Handle, operation.Handle, out IntPtr error);
            try
            {
                operation.Check(error, "读取");
                if (password == IntPtr.Zero) return null;
                int length = 0;
                while (length <= MaximumSecretBytes && Marshal.ReadByte(password, length) != 0) length++;
                if (length == 0 || length > MaximumSecretBytes) throw new InvalidDataException("系统凭据中的 API Key 长度无效。");
                byte[] result = new byte[length];
                Marshal.Copy(password, result, 0, length);
                return result;
            }
            finally { if (password != IntPtr.Zero) PasswordFree(password); }
        }

        private static byte[]? ReadLegacy(string id, NativeOperation operation)
        {
            // GPUI 3.x uses the Secret Service url attribute and a specific label.
            // Search all matching items, then enforce the label before reading a secret.
            using var attributes = new StringTable("url", id);
            IntPtr list = ServiceSearch(IntPtr.Zero, IntPtr.Zero, attributes.Handle, SearchAllUnlockAndLoad,
                operation.Handle, out IntPtr error);
            try
            {
                operation.Check(error, "读取旧版");
                for (IntPtr node = list; node != IntPtr.Zero; node = Marshal.ReadIntPtr(node, IntPtr.Size))
                {
                    IntPtr item = Marshal.ReadIntPtr(node);
                    if (item == IntPtr.Zero) continue;
                    IntPtr label = ItemLabel(item);
                    try
                    {
                        if (!string.Equals(Marshal.PtrToStringUTF8(label), LegacyLabel, StringComparison.Ordinal)) continue;
                    }
                    finally { if (label != IntPtr.Zero) Free(label); }
                    IntPtr itemAttributes = ItemAttributes(item);
                    try
                    {
                        if (itemAttributes == IntPtr.Zero || HashTableLookup(itemAttributes, "username") == IntPtr.Zero)
                            throw new InvalidDataException("旧版系统凭据缺少用户名。");
                    }
                    finally { if (itemAttributes != IntPtr.Zero) HashTableUnref(itemAttributes); }
                    IntPtr value = ItemSecret(item);
                    if (value == IntPtr.Zero) throw new IOException("旧版系统凭据未解锁或无法读取。");
                    try
                    {
                        IntPtr bytes = ValueGet(value, out nuint length);
                        if (bytes == IntPtr.Zero || length == 0 || length > MaximumSecretBytes)
                            throw new InvalidDataException("旧版系统凭据中的 API Key 长度无效。");
                        byte[] result = new byte[checked((int)length)];
                        Marshal.Copy(bytes, result, 0, result.Length);
                        return result;
                    }
                    finally { ValueUnref(value); }
                }
                return null;
            }
            finally
            {
                for (IntPtr node = list; node != IntPtr.Zero; node = Marshal.ReadIntPtr(node, IntPtr.Size))
                {
                    IntPtr item = Marshal.ReadIntPtr(node);
                    if (item != IntPtr.Zero) ObjectUnref(item);
                }
                if (list != IntPtr.Zero) ListFree(list);
            }
        }

        internal static unsafe void Save(string id, byte[] secret, CancellationToken token)
        {
            using var operation = new NativeOperation(token);
            using var attributes = new StringTable("id", id);
            using var schema = new Schema();
            byte[] terminated = new byte[checked(secret.Length + 1)];
            secret.CopyTo(terminated, 0);
            try
            {
                fixed (byte* password = terminated)
                {
                    int success = Store(schema.Handle, attributes.Handle, IntPtr.Zero, "OpenCap 4 AI", password,
                        operation.Handle, out IntPtr error);
                    operation.Check(error, "保存");
                    if (success == 0) throw new IOException("系统凭据保存失败。");
                }
            }
            finally { CryptographicOperations.ZeroMemory(terminated); }
        }

        internal static bool Delete(string id, CancellationToken token)
        {
            using var operation = new NativeOperation(token);
            using var attributes = new StringTable("id", id);
            using var schema = new Schema();
            int removed = Clear(schema.Handle, attributes.Handle, operation.Handle, out IntPtr error);
            operation.Check(error, "删除");
            return removed != 0;
        }

        private sealed class Schema : IDisposable
        {
            internal IntPtr Handle { get; }
            internal Schema()
            {
                // The value 0 is SECRET_SCHEMA_ATTRIBUTE_STRING.
                using var types = new StringTable("id", null);
                Handle = SchemaNew(SchemaName, 0, types.Handle);
                if (Handle == IntPtr.Zero) throw new IOException("无法创建系统凭据查询。");
            }
            public void Dispose() => SchemaUnref(Handle);
        }

        private sealed class StringTable : IDisposable
        {
            private readonly IntPtr _key;
            private readonly IntPtr _value;
            internal IntPtr Handle { get; }
            internal StringTable(string key, string? value)
            {
                _key = Marshal.StringToCoTaskMemUTF8(key);
                try
                {
                    _value = value is null ? IntPtr.Zero : Marshal.StringToCoTaskMemUTF8(value);
                    try
                    {
                        Handle = HashTableNew(Exports.StringHash, Exports.StringEqual);
                        if (Handle == IntPtr.Zero) throw new IOException("无法创建系统凭据查询。");
                        _ = HashTableInsert(Handle, _key, _value);
                    }
                    catch { if (_value != IntPtr.Zero) Marshal.FreeCoTaskMem(_value); throw; }
                }
                catch { Marshal.FreeCoTaskMem(_key); throw; }
            }
            public void Dispose()
            {
                HashTableUnref(Handle);
                Marshal.FreeCoTaskMem(_key);
                if (_value != IntPtr.Zero) Marshal.FreeCoTaskMem(_value);
            }
        }

        private sealed class NativeOperation : IDisposable
        {
            private readonly CancellationToken _userToken;
            private readonly CancellationTokenSource _timeout;
            private readonly CancellationTokenRegistration _registration;
            internal IntPtr Handle { get; }
            internal NativeOperation(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                _userToken = token;
                _timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                _timeout.CancelAfter(TimeSpan.FromSeconds(30));
                Handle = CancellableNew();
                if (Handle == IntPtr.Zero) { _timeout.Dispose(); throw new IOException("无法创建系统凭据操作。"); }
                _registration = _timeout.Token.Register(static state => CancellableCancel((IntPtr)state!), Handle);
            }
            internal void Check(IntPtr error, string action)
            {
                if (error == IntPtr.Zero) return;
                int code = Marshal.ReadInt32(error, sizeof(uint));
                ErrorFree(error);
                if (_userToken.IsCancellationRequested) throw new OperationCanceledException(_userToken);
                if (_timeout.IsCancellationRequested) throw new TimeoutException("系统凭据操作超时，请检查解锁提示或凭据服务。");
                // Do not surface native messages, which may include information from the service.
                throw new IOException($"系统凭据{action}失败（代码 {code}）。请检查凭据服务和解锁状态。");
            }
            public void Dispose()
            {
                _registration.Dispose();
                ObjectUnref(Handle);
                _timeout.Dispose();
            }
        }

        private static class Exports
        {
            // These function pointers remain valid for the process lifetime.
            private static readonly IntPtr Library = NativeLibrary.Load(Glib);
            internal static readonly IntPtr StringHash = NativeLibrary.GetExport(Library, "g_str_hash");
            internal static readonly IntPtr StringEqual = NativeLibrary.GetExport(Library, "g_str_equal");
        }

        [LibraryImport(Secret, EntryPoint = "secret_schema_newv", StringMarshalling = StringMarshalling.Utf8)]
        private static partial IntPtr SchemaNew(string name, int flags, IntPtr attributes);
        [LibraryImport(Secret, EntryPoint = "secret_schema_unref")]
        private static partial void SchemaUnref(IntPtr schema);
        [LibraryImport(Secret, EntryPoint = "secret_password_lookupv_sync")]
        private static partial IntPtr Lookup(IntPtr schema, IntPtr attributes, IntPtr cancellation, out IntPtr error);
        [LibraryImport(Secret, EntryPoint = "secret_password_storev_sync", StringMarshalling = StringMarshalling.Utf8)]
        private static unsafe partial int Store(IntPtr schema, IntPtr attributes, IntPtr collection, string label, byte* password, IntPtr cancellation, out IntPtr error);
        [LibraryImport(Secret, EntryPoint = "secret_password_clearv_sync")]
        private static partial int Clear(IntPtr schema, IntPtr attributes, IntPtr cancellation, out IntPtr error);
        [LibraryImport(Secret, EntryPoint = "secret_password_free")]
        private static partial void PasswordFree(IntPtr password);
        [LibraryImport(Secret, EntryPoint = "secret_service_search_sync")]
        private static partial IntPtr ServiceSearch(IntPtr service, IntPtr schema, IntPtr attributes, int flags, IntPtr cancellation, out IntPtr error);
        [LibraryImport(Secret, EntryPoint = "secret_item_get_label")]
        private static partial IntPtr ItemLabel(IntPtr item);
        [LibraryImport(Secret, EntryPoint = "secret_item_get_attributes")]
        private static partial IntPtr ItemAttributes(IntPtr item);
        [LibraryImport(Secret, EntryPoint = "secret_item_get_secret")]
        private static partial IntPtr ItemSecret(IntPtr item);
        [LibraryImport(Secret, EntryPoint = "secret_value_get")]
        private static partial IntPtr ValueGet(IntPtr value, out nuint length);
        [LibraryImport(Secret, EntryPoint = "secret_value_unref")]
        private static partial void ValueUnref(IntPtr value);
        [LibraryImport(Glib, EntryPoint = "g_hash_table_new")]
        private static partial IntPtr HashTableNew(IntPtr hash, IntPtr equal);
        [LibraryImport(Glib, EntryPoint = "g_hash_table_insert")]
        private static partial int HashTableInsert(IntPtr table, IntPtr key, IntPtr value);
        [LibraryImport(Glib, EntryPoint = "g_hash_table_lookup", StringMarshalling = StringMarshalling.Utf8)]
        private static partial IntPtr HashTableLookup(IntPtr table, string key);
        [LibraryImport(Glib, EntryPoint = "g_hash_table_unref")]
        private static partial void HashTableUnref(IntPtr table);
        [LibraryImport(Glib, EntryPoint = "g_list_free")]
        private static partial void ListFree(IntPtr list);
        [LibraryImport(Glib, EntryPoint = "g_error_free")]
        private static partial void ErrorFree(IntPtr error);
        [LibraryImport(Glib, EntryPoint = "g_free")]
        private static partial void Free(IntPtr memory);
        [LibraryImport(Gio, EntryPoint = "g_cancellable_new")]
        private static partial IntPtr CancellableNew();
        [LibraryImport(Gio, EntryPoint = "g_cancellable_cancel")]
        private static partial void CancellableCancel(IntPtr cancellation);
        [LibraryImport(GObject, EntryPoint = "g_object_unref")]
        private static partial void ObjectUnref(IntPtr instance);
    }
}
