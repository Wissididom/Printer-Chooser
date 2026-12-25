using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace PrinterChooser.Service;

/// <summary>A user as identified by the operating system.</summary>
/// <param name="Id">User ID or SID.</param>
internal abstract record Peer(string Id)
{
    /// <summary>Whether a job that the print system attributes to this user name is theirs.</summary>
    public abstract bool Owns(string userName);
}

/// <summary>Linux and macOS. Names are compared by user ID, so aliases of an account work.</summary>
internal sealed partial record UnixPeer(uint UserId) : Peer(UserId.ToString())
{
    public override bool Owns(string userName) => FindUser(userName) == UserId;

    public static UnixPeer Of(Socket socket)
    {
        if (OperatingSystem.IsMacOS())
        {
            // struct xucred { u_int version; uid_t uid; short ngroups; gid_t groups[16]; }
            var credentials = new byte[76];
            var length = socket.GetRawSocketOption(0 /* SOL_LOCAL */, 1 /* LOCAL_PEERCRED */, credentials);
            if (length < 8 || BitConverter.ToUInt32(credentials) != 0) throw new InvalidOperationException("unknown peer");
            return new UnixPeer(BitConverter.ToUInt32(credentials, 4));
        }
        else
        {
            // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
            var credentials = new byte[12];
            if (socket.GetRawSocketOption(1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, credentials) != 12)
                throw new InvalidOperationException("unknown peer");
            return new UnixPeer(BitConverter.ToUInt32(credentials, 4));
        }
    }

    private static unsafe uint? FindUser(string name)
    {
        const int outOfRange = 34; // ERANGE on both systems
        // struct passwd starts with { char *name; char *password; uid_t uid; ... } on both
        // systems and is smaller than this.
        var entry = stackalloc nint[32];
        for (var size = 16 * 1024; size <= 1024 * 1024; size *= 4)
        {
            var buffer = new byte[size];
            fixed (byte* strings = buffer)
            {
                var error = GetUserByName(name, entry, strings, (nuint)size, out var result);
                if (error == outOfRange) continue;
                return error == 0 && result != 0 ? *(uint*)(entry + 2) : null;
            }
        }
        return null;
    }

    [LibraryImport("libc", EntryPoint = "getpwnam_r", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int GetUserByName(string name, nint* entry, byte* buffer, nuint size, out nint result);
}

/// <summary>Windows. The spooler reports user names without their domain.</summary>
[SupportedOSPlatform("windows")]
internal sealed record WindowsPeer(string Id, string Domain, string Name) : Peer(Id)
{
    public override bool Owns(string userName)
    {
        var separator = userName.IndexOf('\\');
        if (separator >= 0)
            return userName.Equals($@"{Domain}\{Name}", StringComparison.OrdinalIgnoreCase);
        return userName.Equals(Name, StringComparison.OrdinalIgnoreCase) && !HasNamesake();
    }

    /// <summary>
    /// Whether the computer and its domain have different accounts of this name. The broker also
    /// notices namesakes from other domains, but only while both are logged in.
    /// </summary>
    private bool HasNamesake() =>
        new[] { Environment.MachineName, IPGlobalProperties.GetIPGlobalProperties().DomainName }
            .Any(domain => domain.Length > 0 && FindSid(domain, Name) is { } sid && sid != Id);

    private static string? FindSid(string domain, string name)
    {
        try { return new NTAccount(domain, name).Translate(typeof(SecurityIdentifier)).Value; }
        catch (Exception e) when (e is IdentityNotMappedException or SystemException) { return null; }
    }

    public static WindowsPeer Of(NamedPipeServerStream pipe)
    {
        WindowsPeer? peer = null;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true)
                ?? throw new InvalidOperationException("unknown peer");
            var name = identity.Name.Split('\\', 2);
            peer = new WindowsPeer(identity.User!.Value, name[0], name[^1]);
        });
        return peer!;
    }
}
