using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace NexS;

/// <summary>
/// Which program listens on which port, straight from Windows' TCP/UDP tables (no netstat), so a
/// stuck dev server, a forgotten game server or an unknown listener can be found and closed.
/// </summary>
internal static class Ports
{
    internal sealed record Listener(string Protocol, int Port, string Address, int Pid, string Process, string? Path);

    internal static List<Listener> Listening()
    {
        var list = new List<Listener>();
        Read(2, 6, 24, "TCP", list);   // AF_INET, TCP_TABLE_OWNER_PID_LISTENER
        Read(23, 6, 56, "TCP", list);  // AF_INET6
        Read(2, 1, 12, "UDP", list);   // UDP_TABLE_OWNER_PID
        Read(23, 1, 28, "UDP", list);
        var names = new Dictionary<int, (string, string?)>();
        return list.Select(l =>
        {
            if (!names.TryGetValue(l.Pid, out var who))
            {
                try { using var p = System.Diagnostics.Process.GetProcessById(l.Pid); who = (p.ProcessName, Try(() => p.MainModule?.FileName)); }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException) { who = (l.Pid == 4 ? UiLang.Pick("Sistema", "System") : "?", null); }
                names[l.Pid] = who;
            }
            return l with { Process = who.Item1, Path = who.Item2 };
        }).DistinctBy(l => (l.Protocol, l.Port, l.Pid)).OrderBy(l => l.Port).ToList();
    }

    private static string? Try(Func<string?> get) { try { return get(); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; } }

    private static void Read(int family, int protocol, int rowSize, string name, List<Listener> list)
    {
        int size = 0;
        Get(IntPtr.Zero, ref size, family, protocol);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (Get(buffer, ref size, family, protocol) != 0) return;
            int count = Marshal.ReadInt32(buffer);
            bool v6 = family == 23;
            for (int i = 0; i < count; i++)
            {
                IntPtr row = buffer + 4 + i * rowSize;
                // v4 TCP: state, local addr, local port, remote addr, remote port, pid · v4 UDP: addr, port, pid
                // v6 TCP: addr[16], scope, port, raddr[16], rscope, rport, state, pid · v6 UDP: addr[16], scope, port, pid
                int portOffset = protocol == 6 ? (v6 ? 20 : 8) : (v6 ? 20 : 4);
                int pidOffset = rowSize - 4;
                int port = (ushort)IPAddress.NetworkToHostOrder((short)Marshal.ReadInt16(row + portOffset));
                string address = v6 ? new IPAddress(Copy(row, 0, 16)).ToString() : new IPAddress(Copy(row, protocol == 6 ? 4 : 0, 4)).ToString();
                list.Add(new Listener(name, port, address, Marshal.ReadInt32(row + pidOffset), "", null));
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static byte[] Copy(IntPtr row, int offset, int length) { var bytes = new byte[length]; Marshal.Copy(row + offset, bytes, 0, length); return bytes; }

    private static uint Get(IntPtr buffer, ref int size, int family, int protocol) => protocol == 6
        ? GetExtendedTcpTable(buffer, ref size, false, family, 3, 0)  // TCP_TABLE_OWNER_PID_LISTENER
        : GetExtendedUdpTable(buffer, ref size, false, family, 1, 0); // UDP_TABLE_OWNER_PID

    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

    /// <summary>Closes the program behind a port. System processes and NexS itself are refused.</summary>
    internal static string Close(Listener listener)
    {
        if (listener.Pid <= 4 || listener.Pid == Environment.ProcessId || listener.Process is "svchost" or "lsass" or "services" or "wininit" or "System" or "nexs-tun")
            return (UiLang.English ? $"«{listener.Process}» is part of Windows or NexS and can't be closed." : $"«{listener.Process}» es parte de Windows o de NexS; no se cierra desde aquí.");
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(listener.Pid);
            if (process.CloseMainWindow() && process.WaitForExit(2000)) return (UiLang.English ? $"«{listener.Process}» closed." : $"«{listener.Process}» cerrado.");
            process.Kill(entireProcessTree: true);
            return (UiLang.English ? $"«{listener.Process}» force closed." : $"«{listener.Process}» cerrado a la fuerza.");
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return UiLang.Pick("Ese programa ya no está abierto.", "Program already closed."); }
        catch (System.ComponentModel.Win32Exception) { return (UiLang.English ? $"Windows cannot close «{listener.Process}» without administrator access." : $"Windows no deja cerrar «{listener.Process}» sin permisos de administrador."); }
    }
}
