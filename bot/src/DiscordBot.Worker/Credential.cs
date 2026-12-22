using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiscordBot.Worker;

// Match Python private_mode on the opened descriptor. The group bits can be the
// mask of a named-user ACL in a systemd 255 credential mount.
internal static class Credential
{
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetUser();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetGroup();

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Inspect(int _fd, string _path, int _flags, uint _mask, [Out] byte[] _buffer);

    // Match the provisioned 02770 service directories. Do not allow an arbitrary writable group.
    internal static bool IsServiceDirectory(int _mode, uint _owner, uint _group, uint _uid, uint _gid) =>
        _uid != 0 && _gid != 0 && _owner == _uid && _group == _gid &&
        _mode is 0x45f8 or 0x41c0 or 0x41e8; // directory + 02770, 0700 or 0750

    internal static void CheckPath(string _path, bool _writable)
    {
        const int C_CurrentDirectory = -100;
        const int C_NoFollow = 0x100;
        const uint C_Mask = 0x1b; // type, mode, uid and gid
        byte[] info = new byte[256];
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian ||
            Inspect(C_CurrentDirectory, _path, C_NoFollow, C_Mask, info) != 0 ||
            (BitConverter.ToUInt32(info) & C_Mask) != C_Mask)
        { throw new UnauthorizedAccessException(); }
        int mode = BitConverter.ToUInt16(info, 28);
        uint owner = BitConverter.ToUInt32(info, 20), group = BitConverter.ToUInt32(info, 24);
        bool valid = _writable ? IsServiceDirectory(mode, owner, group, GetUser(), GetGroup()) :
            owner == 0 && group == GetGroup() && mode is 0x81a0 or 0x8120; // root config 0640 or 0440
        if (!valid) { throw new UnauthorizedAccessException(); }
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Stat(SafeFileHandle _fd, string _path, int _flags, uint _mask, [Out] byte[] _buffer);

    [DllImport("libc", EntryPoint = "fgetxattr")]
    private static extern nint GetAttribute(SafeFileHandle _fd, string _name, [Out] byte[] _buffer, nuint _length);

    internal static bool IsPrivate(int _mode, uint _owner, uint _user, ReadOnlySpan<byte> _acl)
    {
        if ((_mode & 0xf000) != 0x8000 || _owner != 0 && _owner != _user) { return false; }
        if ((_mode & 63) == 0) { return true; }
        if (_mode != 0x8120 || _owner != 0 || _acl.Length != 44) { return false; }
        Span<byte> expected = stackalloc byte[44];
        Convert.FromHexString("0200000001000400FFFFFFFF020004000000000004000000FFFFFFFF10000400FFFFFFFF20000000FFFFFFFF",
            expected, out _, out _);
        BinaryPrimitives.WriteUInt32LittleEndian(expected[16..], _user);
        return _acl.SequenceEqual(expected);
    }

    internal static string Read(string _path)
    {
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian || new FileInfo(_path).LinkTarget != null)
        { throw new UnauthorizedAccessException(); }
        using var stream = File.OpenRead(_path);
        byte[] info = new byte[256];
        const int C_EmptyPath = 0x1000;
        const uint C_TypeModeUid = 0x0b;
        if (Stat(stream.SafeFileHandle, "", C_EmptyPath, C_TypeModeUid, info) != 0 ||
            (BitConverter.ToUInt32(info) & C_TypeModeUid) != C_TypeModeUid)
        { throw new UnauthorizedAccessException(); }
        int mode = BitConverter.ToUInt16(info, 28);
        byte[] acl = new byte[44];
        if ((mode & 63) != 0 && GetAttribute(stream.SafeFileHandle, "system.posix_acl_access", acl, 44) != 44 ||
            !IsPrivate(mode, BitConverter.ToUInt32(info, 20), GetUser(), acl) || stream.Length is <= 0 or > 4096)
        { throw new UnauthorizedAccessException(); }
        byte[] buffer = new byte[stream.Length];
        stream.ReadExactly(buffer);
        string value = new UTF8Encoding(false, true).GetString(buffer).Trim();
        if (value.Length == 0 || value.Any(char.IsWhiteSpace)) { throw new UnauthorizedAccessException(); }
        return value;
    }
}
