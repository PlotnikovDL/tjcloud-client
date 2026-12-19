using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace TjClient.Core;

public sealed record JournalFolder(string Path, string UserName = "", byte[]? SavedPassword = null, string Label = "")
{
    public const int MaxLabelLength = 128;

    [JsonIgnore] public byte[]? SessionPassword { get; init; }
    [JsonIgnore] public string DisplayName => string.IsNullOrEmpty(Label) ? Path : $"{Label} ({Path})";

    public static string NormalizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        var trimmed = label.Trim();
        if (trimmed.Length > MaxLabelLength)
            throw new ArgumentException($"Название папки не должно быть длиннее {MaxLabelLength} символов.");
        // Отклоняем все категории Unicode "C*" (Control, Format, Surrogate, PrivateUse, OtherNotAssigned)
        // и непарные суррогаты - в точности как серверная проверка unicodedata.category(ch).startswith("C"),
        // чтобы невидимые символы вроде LRM (\u200e) из Проводника не блокировали отправку ответом 422.
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (!Rune.TryGetRuneAt(trimmed, i, out var rune))
                throw new ArgumentException("Название папки не должно содержать управляющие символы.");
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
                throw new ArgumentException("Название папки не должно содержать управляющие символы.");
            i += rune.Utf16SequenceLength - 1;
        }
        return trimmed;
    }

    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
            throw new ArgumentException("Укажите полный локальный или сетевой путь.");
        var full = System.IO.Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("Укажите путь к диску или общей папке без служебного префикса.");
        return System.IO.Path.TrimEndingDirectorySeparator(full);
    }

    public static void Validate(IReadOnlyList<JournalFolder> folders)
    {
        var roots = new List<string>();
        foreach (var folder in folders)
        {
            var path = Normalize(folder.Path);
            var prefix = path.TrimEnd('\\') + "\\";
            if (roots.Any(root => root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || prefix.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Выберите разные папки. Одна папка не должна входить в другую.");
            roots.Add(prefix);
            if (folder.UserName.Length != 0 && !IsShare(path))
                throw new ArgumentException("Для отдельной учётной записи укажите сетевой путь к общей папке.");
            NormalizeLabel(folder.Label);
        }
    }

    internal static bool IsShare(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        && path[2..].Split('\\') is [var host, var share, ..] && host.Length > 0 && host is not ("." or "?")
        && !host.Contains('@') && share.Length > 0 && !share.Equals("DavWWWRoot", StringComparison.OrdinalIgnoreCase);

    public static byte[] ProtectPassword(SecureString password)
    {
        var pointer = Marshal.SecureStringToGlobalAllocUnicode(password);
        var bytes = new byte[checked((password.Length + 1) * 2)];
        try
        {
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(pointer);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

public sealed class FolderAccess : IDisposable
{
    private readonly SafeAccessTokenHandle? token;
    private FolderAccess(SafeAccessTokenHandle? token) => this.token = token;
    public static FolderAccess Current { get; } = new(null);

    public static FolderAccess Open(JournalFolder folder)
    {
        if (folder.UserName.Length == 0) return Current;
        var path = JournalFolder.Normalize(folder.Path);
        if (!JournalFolder.IsShare(path)) throw new ArgumentException("Укажите сетевой путь к общей папке.");
        var protectedBytes = folder.SessionPassword ?? folder.SavedPassword
            ?? throw new UnauthorizedAccessException("Введите пароль в настройках папки.");
        var parts = folder.UserName.Split('\\', 2);
        var domain = parts.Length == 2 ? parts[0] : folder.UserName.Contains('@') ? null : path[2..].Split('\\')[0];
        var bytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            const int newCredentials = 9, winNt50 = 3;
            if (!LogonUserW(parts[^1], domain, pinned.AddrOfPinnedObject(), newCredentials, winNt50, out var handle))
                throw new UnauthorizedAccessException("Проверьте логин и пароль сетевой папки.");
            return new FolderAccess(handle);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            pinned.Free();
        }
    }

    public T Read<T>(Func<T> read) => token == null ? read() : WindowsIdentity.RunImpersonated(token, read);
    public void Read(Action read)
    {
        if (token == null) read();
        else WindowsIdentity.RunImpersonated(token, read);
    }
    public void Dispose() => token?.Dispose();

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUserW(string user, string? domain, IntPtr password, int type, int provider, out SafeAccessTokenHandle handle);
}
