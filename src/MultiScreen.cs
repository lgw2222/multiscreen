using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("MultiScreen")]
[assembly: System.Reflection.AssemblyProduct("MultiScreen")]
[assembly: System.Reflection.AssemblyVersion("4.0.1.0")]

static class Native
{
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    public static bool IsBrowserWindow(IntPtr h) { if (h == IntPtr.Zero || !IsWindow(h)) return false; var c = new StringBuilder(256); GetClassName(h, c, 256); return c.ToString() == "Chrome_WidgetWin_1"; }
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string name);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    // pid -> parent pid for every running process
    public static Dictionary<uint, uint> ParentMap()
    {
        var map = new Dictionary<uint, uint>();
        IntPtr snap = CreateToolhelp32Snapshot(0x2, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W)) };
            if (Process32FirstW(snap, ref e))
                do { map[e.th32ProcessID] = e.th32ParentProcessID; } while (Process32NextW(snap, ref e));
        }
        finally { CloseHandle(snap); }
        return map;
    }

    public static HashSet<uint> Descendants(uint root, Dictionary<uint, uint> parents)
    {
        var set = new HashSet<uint> { root };
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var kv in parents)
                if (!set.Contains(kv.Key) && set.Contains(kv.Value) && kv.Key != kv.Value) { set.Add(kv.Key); grew = true; }
        }
        return set;
    }

    public static void DpiAware()
    {
        try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch { }
        try { SetProcessDPIAware(); } catch { }
    }

    public class Win { public IntPtr Handle; public uint Pid; public string Title; }

    public static List<Win> ChromeClassWindows()
    {
        var list = new List<Win>();
        EnumWindows(delegate (IntPtr h, IntPtr l)
        {
            if (!IsWindowVisible(h)) return true;
            if (GetWindow(h, 4) != IntPtr.Zero) return true;
            var c = new StringBuilder(256); GetClassName(h, c, 256);
            if (c.ToString() != "Chrome_WidgetWin_1") return true;
            var t = new StringBuilder(512); GetWindowText(h, t, 512);
            if (t.Length == 0) return true;
            uint pid; GetWindowThreadProcessId(h, out pid);
            list.Add(new Win { Handle = h, Pid = pid, Title = t.ToString() });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static void Focus(IntPtr h)
    {
        uint dummy;
        IntPtr fg = GetForegroundWindow();
        uint fgThread = GetWindowThreadProcessId(fg, out dummy);
        uint me = GetCurrentThreadId();
        if (fgThread != me) AttachThreadInput(me, fgThread, true);
        BringWindowToTop(h);
        SetForegroundWindow(h);
        if (fgThread != me) AttachThreadInput(me, fgThread, false);
    }

    public static void PressKey(byte vk)
    {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
    }
}

// ---------- Windows Core Audio: mute/unmute individual app sessions ----------
[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int Item(uint index, out IMMDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
}

[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionManager2
{
    [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
    [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
}

[ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionControl2
{
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName(out IntPtr name);
    [PreserveSig] int SetDisplayName(IntPtr name, IntPtr ctx);
    [PreserveSig] int GetIconPath(out IntPtr path);
    [PreserveSig] int SetIconPath(IntPtr path, IntPtr ctx);
    [PreserveSig] int GetGroupingParam(out Guid g);
    [PreserveSig] int SetGroupingParam(IntPtr g, IntPtr ctx);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr n);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
    [PreserveSig] int GetSessionIdentifier(out IntPtr id);
    [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
    [PreserveSig] int GetProcessId(out uint pid);
}

[ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ISimpleAudioVolume
{
    [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
    [PreserveSig] int GetMasterVolume(out float level);
    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}

static class CoreAudio
{
    // For every audio session owned by one of these pids, set mute to the given value.
    public static void Apply(Dictionary<uint, bool> pidMute)
    {
        if (pidMute.Count == 0) return;
        IMMDeviceEnumerator en = null; IMMDeviceCollection col = null;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            if (en.EnumAudioEndpoints(0 /*render*/, 1 /*active*/, out col) != 0 || col == null) return;
            uint n; col.GetCount(out n);
            for (uint i = 0; i < n; i++)
            {
                IMMDevice dev = null; object o = null; IAudioSessionManager2 mgr = null; IAudioSessionEnumerator se = null;
                try
                {
                    if (col.Item(i, out dev) != 0 || dev == null) continue;
                    Guid iid = typeof(IAudioSessionManager2).GUID;
                    if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0 || o == null) continue;
                    mgr = (IAudioSessionManager2)o;
                    if (mgr.GetSessionEnumerator(out se) != 0 || se == null) continue;
                    int c; se.GetCount(out c);
                    for (int k = 0; k < c; k++)
                    {
                        IAudioSessionControl2 ctl = null;
                        try
                        {
                            if (se.GetSession(k, out ctl) != 0 || ctl == null) continue;
                            uint pid; ctl.GetProcessId(out pid);
                            bool want;
                            if (!pidMute.TryGetValue(pid, out want)) continue;
                            var vol = (ISimpleAudioVolume)ctl;
                            bool cur; vol.GetMute(out cur);
                            if (cur != want) { Guid g = Guid.Empty; vol.SetMute(want, ref g); }
                        }
                        catch { }
                        finally { if (ctl != null) Marshal.ReleaseComObject(ctl); }
                    }
                }
                catch { }
                finally
                {
                    if (se != null) Marshal.ReleaseComObject(se);
                    if (o != null) Marshal.ReleaseComObject(o);
                    if (dev != null) Marshal.ReleaseComObject(dev);
                }
            }
        }
        catch { }
        finally
        {
            if (col != null) Marshal.ReleaseComObject(col);
            if (en != null) Marshal.ReleaseComObject(en);
        }
    }
}

// ---------- Link to the MultiScreen Chrome extension (it mutes/unmutes tabs per screen) ----------
static class Bridge
{
    public const int Port = 47811;
    static readonly List<NetworkStream> clients = new List<NetworkStream>();
    static readonly object L = new object();

    public static bool Connected { get { lock (L) return clients.Count > 0; } }

    public static void Start()
    {
        var t = new Thread(Listen) { IsBackground = true };
        t.Start();
    }

    static void Listen()
    {
        TcpListener l;
        l = null;
        for (int i = 0; i < 40 && l == null; i++)
            try { l = new TcpListener(IPAddress.Loopback, Port); l.Start(); } catch { l = null; Thread.Sleep(500); }
        if (l == null) return;
        while (true)
        {
            try
            {
                var c = l.AcceptTcpClient();
                var th = new Thread(() => Handle(c)) { IsBackground = true };
                th.Start();
            }
            catch { Thread.Sleep(500); }
        }
    }

    static bool ReadExact(NetworkStream ns, byte[] b, int n)
    {
        int got = 0;
        while (got < n) { int r = ns.Read(b, got, n - got); if (r <= 0) return false; got += r; }
        return true;
    }

    static void Handle(TcpClient c)
    {
        NetworkStream ns = null;
        try
        {
            ns = c.GetStream();
            var buf = new byte[8192]; int len = 0;
            while (len < buf.Length)
            {
                int n = ns.Read(buf, len, buf.Length - len); if (n <= 0) return; len += n;
                if (Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n")) break;
            }
            string req = Encoding.ASCII.GetString(buf, 0, len);
            var km = Regex.Match(req, @"Sec-WebSocket-Key:\s*(\S+)", RegexOptions.IgnoreCase);
            var om = Regex.Match(req, @"Origin:\s*(\S+)", RegexOptions.IgnoreCase);
            // only browser extensions may connect (never a web page)
            if (!km.Success || !om.Success || !(om.Groups[1].Value.StartsWith("chrome-extension://") || om.Groups[1].Value.StartsWith("extension://"))) return;
            string accept;
            using (var sha = SHA1.Create())
                accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(km.Groups[1].Value + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            var resp = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
            ns.Write(resp, 0, resp.Length);
            lock (L) clients.Add(ns);
            Send(ns, StateJson());

            var hdr = new byte[2];
            while (true)
            {
                if (!ReadExact(ns, hdr, 2)) break;
                int op = hdr[0] & 0x0F; bool masked = (hdr[1] & 0x80) != 0; long plen = hdr[1] & 0x7F;
                if (plen == 126) { var b = new byte[2]; if (!ReadExact(ns, b, 2)) break; plen = (b[0] << 8) | b[1]; }
                else if (plen == 127) { var b = new byte[8]; if (!ReadExact(ns, b, 8)) break; plen = 0; for (int i = 0; i < 8; i++) plen = (plen << 8) | b[i]; }
                if (masked) { var m = new byte[4]; if (!ReadExact(ns, m, 4)) break; }
                if (plen > (1 << 20)) break;
                var payload = new byte[plen];
                if (plen > 0 && !ReadExact(ns, payload, (int)plen)) break;
                if (op == 8) break;
            }
        }
        catch { }
        finally
        {
            if (ns != null) lock (L) clients.Remove(ns);
            try { c.Close(); } catch { }
        }
    }

    static void Send(NetworkStream ns, string text)
    {
        var p = Encoding.UTF8.GetBytes(text);
        var f = new List<byte> { 0x81 };
        if (p.Length < 126) f.Add((byte)p.Length);
        else { f.Add(126); f.Add((byte)(p.Length >> 8)); f.Add((byte)(p.Length & 0xFF)); }
        f.AddRange(p);
        var arr = f.ToArray();
        lock (ns) ns.Write(arr, 0, arr.Length);
    }

    public static void Push()
    {
        string j = StateJson();
        List<NetworkStream> cs; lock (L) cs = clients.ToList();
        foreach (var ns in cs)
            try { Send(ns, j); } catch { lock (L) clients.Remove(ns); }
    }

    // muted flag for each screen, ordered top-to-bottom then left-to-right (the extension orders displays the same way)
    static string StateJson()
    {
        var screens = Screen.AllScreens.OrderBy(s => s.Bounds.Y).ThenBy(s => s.Bounds.X).ToList();
        return "{\"type\":\"state\",\"screens\":[" + string.Join(",", screens.Select(s => Audio.IsLive(s.DeviceName) && Audio.IsMuted(s.DeviceName) ? "true" : "false")) + "]}";
    }
}

static class Helper
{
    public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiScreen", "ChromeExtension"); } }

    const string Manifest = @"{
  ""manifest_version"": 3,
  ""name"": ""MultiScreen Sound"",
  ""version"": ""1.0"",
  ""description"": ""Lets the MultiScreen app mute and unmute the stream on each screen."",
  ""permissions"": [""tabs"", ""system.display"", ""alarms""],
  ""background"": { ""service_worker"": ""background.js"" },
  ""icons"": { ""128"": ""icon.png"" }
}";

    const string Script = @"// MultiScreen Sound: receives which screens should be muted from the MultiScreen app on this PC
const PORT = 47811;
let ws = null, state = null;

function connect() {
  if (ws && (ws.readyState === 0 || ws.readyState === 1)) return;
  try { ws = new WebSocket('ws://127.0.0.1:' + PORT + '/'); } catch (e) { return; }
  ws.onmessage = (e) => { try { state = JSON.parse(e.data); apply(); } catch (_) {} };
  ws.onclose = () => { ws = null; setTimeout(connect, 3000); };
  ws.onerror = () => {};
}

async function apply() {
  if (!state || !state.screens) return;
  const displays = (await chrome.system.display.getInfo())
    .slice().sort((a, b) => (a.bounds.top - b.bounds.top) || (a.bounds.left - b.bounds.left));
  const wins = await chrome.windows.getAll({ populate: true });
  for (const w of wins) {
    if (w.type === 'normal') continue;               // only MultiScreen's app-style windows, never your normal browsing
    if (typeof w.left !== 'number') continue;
    const cx = w.left + w.width / 2, cy = w.top + w.height / 2;
    const idx = displays.findIndex(d => cx >= d.bounds.left && cx < d.bounds.left + d.bounds.width &&
                                        cy >= d.bounds.top && cy < d.bounds.top + d.bounds.height);
    if (idx < 0 || idx >= state.screens.length) continue;
    const want = !!state.screens[idx];
    for (const t of (w.tabs || [])) {
      const muted = !!(t.mutedInfo && t.mutedInfo.muted);
      if (muted !== want) chrome.tabs.update(t.id, { muted: want });
    }
  }
}

chrome.alarms.create('multiscreen-keepalive', { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener(connect);
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
chrome.windows.onCreated.addListener(() => setTimeout(apply, 1500));
connect();
";

    public static void Write()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(Path.Combine(Dir, "manifest.json"), Manifest);
            File.WriteAllText(Path.Combine(Dir, "background.js"), Script);
            string png = Path.Combine(Dir, "icon.png");
            if (!File.Exists(png))
                using (var ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
                using (var bmp = new Bitmap(ic.ToBitmap(), 128, 128)) bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
        }
        catch { }
    }
}

// ---------- Remote control: a small web page your phone / other PC opens over your home Wi-Fi ----------
static class Json
{
    public static string S(string v)
    {
        if (v == null) return "null";
        var sb = new StringBuilder("\"");
        foreach (char ch in v)
        {
            if (ch == '"') sb.Append("\\\"");
            else if (ch == '\\') sb.Append("\\\\");
            else if (ch < 32) sb.Append("\\u" + ((int)ch).ToString("x4"));
            else sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }
    public static string C(Color c) { return S("#" + c.R.ToString("x2") + c.G.ToString("x2") + c.B.ToString("x2")); }
    public static string F(double d) { return d.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture); }
}

// ---------- Remote mouse / keyboard + screen picture for the remote's live view ----------
static class RemoteInput
{
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public InputUnion u; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);

    static readonly object InLock = new object();
    static readonly object CapLock = new object();

    public static List<Screen> Screens() { return Screen.AllScreens.OrderBy(s => s.Bounds.Y).ThenBy(s => s.Bounds.X).ToList(); }

    static void Send(params INPUT[] items) { SendInput((uint)items.Length, items, Marshal.SizeOf(typeof(INPUT))); }
    static INPUT Mouse(uint flags, int data = 0) { var i = new INPUT { type = 0 }; i.u.mi.dwFlags = flags; i.u.mi.mouseData = (uint)data; return i; }
    static INPUT Key(ushort vk, bool up, bool ext = false)
    {
        var i = new INPUT { type = 1 }; i.u.ki.wVk = vk;
        i.u.ki.dwFlags = (up ? 2u : 0u) | (ext ? 1u : 0u); return i;
    }
    static INPUT Uni(char ch, bool up) { var i = new INPUT { type = 1 }; i.u.ki.wScan = ch; i.u.ki.dwFlags = 4u | (up ? 2u : 0u); return i; }

    public static void MoveTo(Screen s, double rx, double ry)
    {
        var b = s.Bounds;
        rx = Math.Max(0, Math.Min(0.9999, rx)); ry = Math.Max(0, Math.Min(0.9999, ry));
        SetCursorPos(b.Left + (int)(rx * b.Width), b.Top + (int)(ry * b.Height));
    }

    public static void Click(bool right)
    {
        lock (InLock) Send(Mouse(right ? 0x0008u : 0x0002u), Mouse(right ? 0x0010u : 0x0004u));
    }

    public static void Scroll(int notches)
    {
        lock (InLock) Send(Mouse(0x0800, notches * 120));
    }

    public static void Text(string s)
    {
        lock (InLock)
            foreach (char ch in s)
            {
                if (ch == '\n' || ch == '\r') { Send(Key(0x0D, false), Key(0x0D, true)); continue; }
                Send(Uni(ch, false), Uni(ch, true));
            }
    }

    static readonly Dictionary<string, ushort> Named = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase) {
        {"Enter",0x0D},{"Backspace",0x08},{"Escape",0x1B},{"Esc",0x1B},{"Tab",0x09},{"Space",0x20},{" ",0x20},
        {"ArrowLeft",0x25},{"ArrowUp",0x26},{"ArrowRight",0x27},{"ArrowDown",0x28},{"Delete",0x2E},{"Home",0x24},{"End",0x23},
        {"PageUp",0x21},{"PageDown",0x22},{"Insert",0x2D},
        {"F1",0x70},{"F2",0x71},{"F3",0x72},{"F4",0x73},{"F5",0x74},{"F6",0x75},{"F7",0x76},{"F8",0x77},{"F9",0x78},{"F10",0x79},{"F11",0x7A},{"F12",0x7B},
        {"MediaPlayPause",0xB3},{"AudioVolumeMute",0xAD},{"AudioVolumeDown",0xAE},{"AudioVolumeUp",0xAF}
    };
    static readonly HashSet<ushort> Extended = new HashSet<ushort> { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E };

    // key: a name above, or a single letter/digit (used with ctrl/alt), mods: "ctrl,shift,alt"
    public static bool KeyPress(string key, string mods)
    {
        ushort vk;
        if (!Named.TryGetValue(key ?? "", out vk))
        {
            if (key != null && key.Length == 1 && char.IsLetterOrDigit(key[0])) vk = (ushort)char.ToUpperInvariant(key[0]);
            else return false;
        }
        mods = (mods ?? "").ToLowerInvariant();
        var down = new List<INPUT>(); var up = new List<INPUT>();
        if (mods.Contains("ctrl")) { down.Add(Key(0x11, false)); up.Insert(0, Key(0x11, true)); }
        if (mods.Contains("shift")) { down.Add(Key(0x10, false)); up.Insert(0, Key(0x10, true)); }
        if (mods.Contains("alt")) { down.Add(Key(0x12, false)); up.Insert(0, Key(0x12, true)); }
        bool ext = Extended.Contains(vk);
        lock (InLock) Send(down.Concat(new[] { Key(vk, false, ext), Key(vk, true, ext) }).Concat(up).ToArray());
        return true;
    }

    // JPEG picture of one screen, scaled to the requested width, with the mouse pointer marked.
    public static byte[] Frame(Screen s, int width)
    {
        var b = s.Bounds;
        lock (CapLock)
        {
            using (var full = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(full)) g.CopyFromScreen(b.Left, b.Top, 0, 0, b.Size, CopyPixelOperation.SourceCopy);
                int tw = Math.Max(320, Math.Min(width, b.Width));
                int th = Math.Max(1, b.Height * tw / b.Width);
                using (var small = new Bitmap(tw, th, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                {
                    using (var g2 = Graphics.FromImage(small))
                    {
                        g2.InterpolationMode = InterpolationMode.Bilinear;
                        g2.DrawImage(full, 0, 0, tw, th);
                        POINT p; bool havePos = false;
                        try { havePos = GetCursorPos(out p); } catch { p = new POINT(); }
                        if (havePos && b.Contains(p.X, p.Y))
                        {
                            float cx = (p.X - b.Left) * tw / (float)b.Width, cy = (p.Y - b.Top) * th / (float)b.Height;
                            g2.SmoothingMode = SmoothingMode.AntiAlias;
                            var arrow = new PointF[] { new PointF(cx, cy), new PointF(cx, cy + 18), new PointF(cx + 5, cy + 13), new PointF(cx + 9, cy + 21), new PointF(cx + 12, cy + 19), new PointF(cx + 8, cy + 12), new PointF(cx + 14, cy + 12) };
                            g2.FillPolygon(Brushes.White, arrow);
                            using (var pen = new Pen(Color.Black, 1.5f)) g2.DrawPolygon(pen, arrow);
                        }
                    }
                    var enc = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                    var ps = new System.Drawing.Imaging.EncoderParameters(1);
                    ps.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 62L);
                    using (var ms = new MemoryStream()) { small.Save(ms, enc, ps); return ms.ToArray(); }
                }
            }
        }
    }
}

static class Remote
{
    public const int Port = 47812;
    public static MainForm Form;
    public static bool Running;

    public static string Token
    {
        get
        {
            if (string.IsNullOrEmpty(Settings.RemoteKey))
            {
                const string a = "abcdefghjkmnpqrstuvwxyz23456789";
                var b = new byte[8]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
                var sb = new StringBuilder(); foreach (var x in b) sb.Append(a[x % a.Length]);
                Settings.RemoteKey = sb.ToString(); Settings.Save();
            }
            return Settings.RemoteKey;
        }
    }

    // Home-network addresses of this PC, best first (adapters with a router first).
    public static List<string> LanAddresses()
    {
        var withGw = new List<string>(); var other = new List<string>();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                var props = ni.GetIPProperties();
                bool gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || !IsPrivate(ua.Address) || IPAddress.IsLoopback(ua.Address)) continue;
                    var s = ua.Address.ToString();
                    if (s.StartsWith("169.254.")) continue;
                    (gw ? withGw : other).Add(s);
                }
            }
        }
        catch { }
        var list = withGw.Concat(other).Distinct().ToList();
        if (list.Count == 0)
            try { list = Dns.GetHostAddresses(Dns.GetHostName()).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).Select(a => a.ToString()).ToList(); } catch { }
        return list;
    }

    public static string Link(string ip) { return "http://" + ip + ":" + Port + "/?k=" + Token; }

    static bool IsPrivate(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }

    public static void Start()
    {
        var unused = Token;   // make sure the private key exists before anyone connects
        var t = new Thread(Listen) { IsBackground = true };
        t.Start();
    }

    static void Listen()
    {
        TcpListener l;
        l = null;
        for (int i = 0; i < 40 && l == null; i++)
            try { l = new TcpListener(IPAddress.Any, Port); l.Start(); } catch { l = null; Thread.Sleep(500); }
        if (l == null) return;
        Running = true;
        while (true)
        {
            try
            {
                var c = l.AcceptTcpClient();
                var th = new Thread(() => Handle(c)) { IsBackground = true };
                th.Start();
            }
            catch { Thread.Sleep(500); }
        }
    }

    static string Resource(string name)
    {
        using (var s = typeof(Remote).Assembly.GetManifestResourceStream(name))
        using (var r = new StreamReader(s, Encoding.UTF8)) return r.ReadToEnd();
    }

    static void Write(NetworkStream ns, int code, string type, string body)
    {
        WriteBytes(ns, code, type + "; charset=utf-8", Encoding.UTF8.GetBytes(body));
    }

    static void WriteBytes(NetworkStream ns, int code, string type, byte[] b)
    {
        string status = code == 200 ? "OK" : code == 403 ? "Forbidden" : "Not Found";
        var h = Encoding.ASCII.GetBytes("HTTP/1.1 " + code + " " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + b.Length +
                                        "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        ns.Write(h, 0, h.Length); ns.Write(b, 0, b.Length);
    }

    static void Handle(TcpClient c)
    {
        try
        {
            c.ReceiveTimeout = 5000; c.SendTimeout = 5000;
            var remoteIp = ((IPEndPoint)c.Client.RemoteEndPoint).Address;
            var ns = c.GetStream();
            if (!IsPrivate(remoteIp)) return;                     // home network only

            var buf = new byte[8192]; int len = 0;
            while (len < buf.Length)
            {
                int n = ns.Read(buf, len, buf.Length - len); if (n <= 0) break; len += n;
                if (Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n")) break;
            }
            string first = Encoding.ASCII.GetString(buf, 0, len).Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
            var parts = first.Split(' ');
            if (parts.Length < 2 || parts[0] != "GET") { Write(ns, 404, "text/plain", "Not found"); return; }

            string target = parts[1], path = target, qs = "";
            int qi = target.IndexOf('?'); if (qi >= 0) { path = target.Substring(0, qi); qs = target.Substring(qi + 1); }
            var q = new Dictionary<string, string>();
            foreach (var kv in qs.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int e = kv.IndexOf('=');
                string k = Uri.UnescapeDataString((e < 0 ? kv : kv.Substring(0, e)).Replace('+', ' '));
                string v = e < 0 ? "" : Uri.UnescapeDataString(kv.Substring(e + 1).Replace('+', ' '));
                q[k] = v;
            }

            if (path == "/pair")
            {
                if (!IPAddress.IsLoopback(remoteIp)) { Write(ns, 403, "text/plain", "Open this from the PC running MultiScreen."); return; }
                var ips = LanAddresses();
                string links = string.Join(",", ips.Select(ip => Json.S(Link(ip))));
                Write(ns, 200, "text/html", Resource("pair.html").Replace("__LINKS__", "[" + links + "]"));
                return;
            }

            string key; q.TryGetValue("k", out key);
            if (key != Token)
            {
                Write(ns, 403, "text/html", "<html><body style='font-family:sans-serif;background:#160e26;color:#fff;padding:24px'><h2>MultiScreen</h2><p>This link is missing its key. On the PC, click <b>📱 Phone remote</b> in MultiScreen and scan the code again.</p></body></html>");
                return;
            }

            if (path == "/" || path == "/remote") { Write(ns, 200, "text/html", Resource("remote.html")); return; }
            if (path == "/manifest.json")
            {
                Write(ns, 200, "application/json", "{\"name\":\"MultiScreen Remote\",\"short_name\":\"MultiScreen\",\"start_url\":\"/?k=" + Token + "\",\"display\":\"standalone\",\"background_color\":\"#160e26\",\"theme_color\":\"#160e26\"}");
                return;
            }
            if (path == "/api/frame" || path == "/api/input")
            {
                var scr = RemoteInput.Screens();
                string sv; q.TryGetValue("screen", out sv);
                int n; if (!int.TryParse(sv, out n) || n < 1 || n > scr.Count) { Write(ns, 404, "text/plain", "No such screen"); return; }
                var screen = scr[n - 1];
                double x = 0.5, y = 0.5; string xs, ys;
                if (q.TryGetValue("x", out xs)) double.TryParse(xs, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x);
                if (q.TryGetValue("y", out ys)) double.TryParse(ys, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out y);
                if (path == "/api/frame")
                {
                    string ws; int w = 960; if (q.TryGetValue("w", out ws)) int.TryParse(ws, out w);
                    WriteBytes(ns, 200, "image/jpeg", RemoteInput.Frame(screen, Math.Max(320, Math.Min(w, 1920))));
                    return;
                }
                string t; q.TryGetValue("t", out t);
                bool ok = true;
                switch (t)
                {
                    case "click": RemoteInput.MoveTo(screen, x, y); RemoteInput.Click(false); break;
                    case "rclick": RemoteInput.MoveTo(screen, x, y); RemoteInput.Click(true); break;
                    case "move": RemoteInput.MoveTo(screen, x, y); break;
                    case "scroll":
                        { string d; int notches = 0; q.TryGetValue("d", out d); int.TryParse(d, out notches);
                          RemoteInput.MoveTo(screen, x, y); RemoteInput.Scroll(Math.Max(-10, Math.Min(10, notches))); break; }
                    case "text": { string txt; q.TryGetValue("s", out txt); if (!string.IsNullOrEmpty(txt) && txt.Length <= 500) RemoteInput.Text(txt); else ok = false; break; }
                    case "key": { string k2, m2; q.TryGetValue("key", out k2); q.TryGetValue("mods", out m2); ok = RemoteInput.KeyPress(k2, m2); break; }
                    default: ok = false; break;
                }
                Write(ns, 200, "application/json", "{\"ok\":" + (ok ? "true" : "false") + "}");
                return;
            }
            if (path == "/api/state") { Write(ns, 200, "application/json", (string)Form.Invoke(new Func<string>(Form.RemoteState))); return; }
            if (path == "/api/do")
            {
                string res = (string)Form.Invoke(new Func<Dictionary<string, string>, string>(Form.RemoteDo), q);
                Write(ns, 200, "application/json", res);
                return;
            }
            Write(ns, 404, "text/plain", "Not found");
        }
        catch { }
        finally { try { c.Close(); } catch { } }
    }
}

// ---------- Auto-update from GitHub (lgw2222/multiscreen) ----------
static class Updater
{
    public const string Version = "4.0.1";
    const string Base = "https://raw.githubusercontent.com/lgw2222/multiscreen/main/";
    public static string Status = "";
    static int busy;

    static Version Parse(string v) { Version r; return System.Version.TryParse((v ?? "").Trim(), out r) ? r : new Version(0, 0); }

    static WebClient Client()
    {
        try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }  // TLS 1.2
        var wc = new WebClient();
        wc.Headers[HttpRequestHeader.UserAgent] = "MultiScreen/" + Version;
        wc.Headers[HttpRequestHeader.CacheControl] = "no-cache";
        return wc;
    }

    // Returns the downloaded new exe path, or null if already up to date / failed.
    public static string CheckAndDownload()
    {
        if (Interlocked.Exchange(ref busy, 1) == 1) return null;
        try
        {
            string latest;
            using (var wc = Client()) latest = wc.DownloadString(Base + "version.txt?t=" + DateTime.UtcNow.Ticks).Trim();
            if (Parse(latest) <= Parse(Version)) { Status = "Up to date (v" + Version + ")"; return null; }

            string exe = Application.ExecutablePath;
            string dir = Path.GetDirectoryName(exe);
            string tmp = Path.Combine(dir, "MultiScreen.new.exe");
            using (var wc = Client()) wc.DownloadFile(Base + "MultiScreen.exe?t=" + DateTime.UtcNow.Ticks, tmp);
            var head = new byte[2];
            using (var f = File.OpenRead(tmp)) { if (f.Length < 50000 || f.Read(head, 0, 2) != 2) throw new Exception("bad download"); }
            if (head[0] != 'M' || head[1] != 'Z') throw new Exception("bad download");
            Status = "Update v" + latest + " downloaded";
            return tmp;
        }
        catch (Exception ex) { Status = "Update check failed: " + ex.Message; return null; }
        finally { Interlocked.Exchange(ref busy, 0); }
    }

    // Swap the files and restart. A running exe can be renamed on Windows, just not overwritten.
    public static void Apply(string newExe, bool startHidden, System.Threading.Mutex single)
    {
        string exe = Application.ExecutablePath;
        string old = Path.Combine(Path.GetDirectoryName(exe), "MultiScreen.old.exe");
        try { if (File.Exists(old)) File.Delete(old); } catch { }
        File.Move(exe, old);
        File.Move(newExe, exe);
        try { single.ReleaseMutex(); } catch { }
        try { single.Close(); } catch { }
        Process.Start(new ProcessStartInfo(exe, "--updated" + (startHidden ? " --tray" : "")) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
    }

    public static void CleanupOld()
    {
        string old = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "MultiScreen.old.exe");
        for (int i = 0; i < 10; i++)
        {
            try { if (File.Exists(old)) File.Delete(old); return; } catch { Thread.Sleep(500); }
        }
    }
}

class Service
{
    public string Key, Name, Url, Match; public Color Color; public Color Text = Color.White;
    public Service(string k, string n, string u, string m, Color c) { Key = k; Name = n; Url = u; Match = m; Color = c; }
}

static class Catalog
{
    public static readonly List<Service> All = new List<Service> {
        new Service("youtubetv", "YouTube TV",  "https://tv.youtube.com/",                    "YouTube TV|tv\\.youtube",   Color.FromArgb(204, 0, 0)),
        new Service("youtube",   "YouTube",     "https://www.youtube.com/",                   "YouTube|youtube\\.com",     Color.FromArgb(230, 33, 23)),
        new Service("netflix",   "Netflix",     "https://www.netflix.com/browse",             "Netflix",                   Color.FromArgb(20, 20, 20)) { Text = Color.FromArgb(229, 9, 20) },
        new Service("prime",     "Prime Video", "https://www.amazon.com/gp/video/storefront", "Prime Video|amazon\\.com",  Color.FromArgb(0, 120, 200)),
        new Service("paramount", "Paramount+",  "https://www.paramountplus.com/",             "Paramount",                 Color.FromArgb(0, 100, 255)),
        new Service("twitch",    "Twitch",      "https://www.twitch.tv/",                     "Twitch",                    Color.FromArgb(145, 70, 255)),
        new Service("hbomax",    "HBO Max",     "https://play.hbomax.com/",                   "Max",                       Color.FromArgb(0, 40, 160)),
        new Service("hulu",      "Hulu",        "https://www.hulu.com/",                      "Hulu",                      Color.FromArgb(28, 231, 131)) { Text = Color.FromArgb(10, 10, 10) },
        new Service("peacock",   "Peacock",     "https://www.peacocktv.com/",                 "Peacock",                   Color.FromArgb(10, 10, 10)) { Text = Color.FromArgb(255, 200, 40) },
        new Service("disney",    "Disney+",     "https://www.disneyplus.com/",                "Disney",                    Color.FromArgb(17, 60, 207)),
        new Service("espn",      "ESPN",        "https://www.espn.com/watch/",                "ESPN",                      Color.FromArgb(200, 16, 46)),
        new Service("nba",       "NBA",         "https://www.nba.com/watch",                  "NBA",                       Color.FromArgb(29, 66, 138)),
    };
    public static Service Find(string key) { return All.FirstOrDefault(s => s.Key == key); }
    public static Service Custom(string url)
    {
        Uri u; string host = Uri.TryCreate(url, UriKind.Absolute, out u) ? u.Host : url;
        return new Service("url:" + url, host.Replace("www.", ""), url, Regex.Escape(host), Color.FromArgb(70, 70, 92));
    }
    public static Service FromKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (key.StartsWith("url:")) return Custom(key.Substring(4));
        return Find(key);
    }
}

static class Launcher
{
    static string browserExe;
    public static string BrowserExe
    {
        get
        {
            if (browserExe != null) return browserExe;
            string pf = Environment.GetEnvironmentVariable("ProgramFiles") ?? "";
            string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "";
            string local = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";
            var c = new[] {
                Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
            };
            foreach (var p in c) if (File.Exists(p)) return browserExe = p;
            throw new Exception("Couldn't find Google Chrome or Microsoft Edge on this PC.");
        }
    }

    static List<Native.Win> BrowserWindows()
    {
        string name = Path.GetFileNameWithoutExtension(BrowserExe);
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName(name)) { pids.Add((uint)p.Id); p.Dispose(); }
        return Native.ChromeClassWindows().Where(w => pids.Contains(w.Pid)).ToList();
    }

    public static string ProfileDir(Screen scr)
    {
        string id = Regex.Replace(scr.DeviceName, "[^A-Za-z0-9]", "");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiScreen", "Profiles", id);
    }

    public static void Close(IntPtr h)
    {
        if (Native.IsBrowserWindow(h)) Native.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
    }

    // Opens svc on one screen, closing whatever this app had put there. Returns the new window.
    public static IntPtr OpenOn(Screen scr, Service svc, bool fullscreen)
    {
        IntPtr old;
        if (Settings.Windows.TryGetValue(scr.DeviceName, out old)) { Close(old); Thread.Sleep(300); }

        Audio.PrepareMute(scr.DeviceName);
        var before = new HashSet<long>(BrowserWindows().Select(w => w.Handle.ToInt64()));
        string args = "--app=\"" + svc.Url + "\"";
        Process.Start(new ProcessStartInfo(BrowserExe, args) { UseShellExecute = false });

        Native.Win win = null;
        var sw = Stopwatch.StartNew();
        while (win == null && sw.Elapsed.TotalSeconds < 20)
        {
            Thread.Sleep(250);
            var fresh = BrowserWindows().Where(w => !before.Contains(w.Handle.ToInt64())).ToList();
            win = fresh.FirstOrDefault(w => Regex.IsMatch(w.Title, svc.Match, RegexOptions.IgnoreCase));
            if (win == null && fresh.Count > 0 && sw.Elapsed.TotalSeconds > 6) win = fresh[0];
        }
        if (win == null) return IntPtr.Zero;

        var a = scr.WorkingArea;
        Native.ShowWindow(win.Handle, 9);
        Native.SetWindowPos(win.Handle, IntPtr.Zero, a.X, a.Y, a.Width, a.Height, 0x0040);
        Thread.Sleep(200);
        Native.ShowWindow(win.Handle, 3);
        if (fullscreen)
        {
            Thread.Sleep(700);
            Native.Focus(win.Handle);
            Thread.Sleep(200);
            Native.PressKey(0x7A); // F11
        }
        Settings.Windows[scr.DeviceName] = win.Handle;
        Settings.Assign[scr.DeviceName] = svc.Key;
        Settings.Save();
        return win.Handle;
    }

    public static int CloseAll()
    {
        int n = 0;
        foreach (var h in Settings.Windows.Values.ToList()) if (Native.IsBrowserWindow(h)) { Close(h); n++; }
        Settings.Windows.Clear();
        Settings.Save();
        return n;
    }

    public static void CloseOn(Screen scr)
    {
        IntPtr h;
        if (Settings.Windows.TryGetValue(scr.DeviceName, out h)) { Close(h); Settings.Windows.Remove(scr.DeviceName); }
        Settings.Assign.Remove(scr.DeviceName);
        Settings.Save();
    }
}

static class Settings
{
    static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiScreen"); } }
    static string FilePath { get { return Path.Combine(Dir, "settings.txt"); } }
    public static bool FullScreen = true;
    public static Dictionary<string, string> Assign = new Dictionary<string, string>();   // screen -> service key
    public static Dictionary<string, IntPtr> Windows = new Dictionary<string, IntPtr>();  // screen -> window we opened
    public static Dictionary<string, bool> Muted = new Dictionary<string, bool>();       // screen -> muted?
    public static bool AllSound = false;
    public static bool FollowClick = true;
    public static bool OnTop = false;
    public static string RemoteKey = "";
    static readonly object Lock = new object();

    public static void Load()
    {
        try
        {
            foreach (var line in File.ReadAllLines(FilePath))
            {
                int i = line.IndexOf('='); if (i < 0) continue;
                string k = line.Substring(0, i), v = line.Substring(i + 1);
                if (k == "fullscreen") FullScreen = v == "1";
                else if (k == "allsound") AllSound = v == "1";
                else if (k == "follow") FollowClick = v == "1";
                else if (k == "ontop") OnTop = v == "1";
                else if (k == "remotekey") RemoteKey = v;
                else if (k.StartsWith("mute|")) Muted[k.Substring(5)] = v == "1";
                else if (k.StartsWith("assign|")) Assign[k.Substring(7)] = v;
                else if (k.StartsWith("win|")) { long h; if (long.TryParse(v, out h)) Windows[k.Substring(4)] = new IntPtr(h); }
            }
        }
        catch { }
    }

    public static void Save()
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var lines = new List<string> { "fullscreen=" + (FullScreen ? "1" : "0"), "allsound=" + (AllSound ? "1" : "0"), "follow=" + (FollowClick ? "1" : "0"), "ontop=" + (OnTop ? "1" : "0"), "remotekey=" + RemoteKey };
                foreach (var kv in Muted) lines.Add("mute|" + kv.Key + "=" + (kv.Value ? "1" : "0"));
                foreach (var kv in Assign) lines.Add("assign|" + kv.Key + "=" + kv.Value);
                foreach (var kv in Windows) lines.Add("win|" + kv.Key + "=" + kv.Value.ToInt64());
                File.WriteAllLines(FilePath, lines);
            }
            catch { }
        }
    }
}

static class Audio
{
    static readonly object Lock = new object();

    public static bool IsLive(string dev) { IntPtr h; return Settings.Windows.TryGetValue(dev, out h) && Native.IsBrowserWindow(h); }
    public static bool IsMuted(string dev) { bool m; return Settings.Muted.TryGetValue(dev, out m) && m; }

    // Called right before a screen gets a new stream: decide if it should be heard.
    public static void PrepareMute(string dev)
    {
        lock (Lock)
        {
            if (Settings.AllSound) { Settings.Muted[dev] = false; return; }
            bool someoneElseHeard = Settings.Windows.Keys.Any(k => k != dev && IsLive(k) && !IsMuted(k));
            Settings.Muted[dev] = someoneElseHeard;
        }
    }

    public static void Solo(string dev)
    {
        lock (Lock)
        {
            Settings.AllSound = false;
            foreach (var k in Settings.Windows.Keys.ToList()) Settings.Muted[k] = true;
            Settings.Muted[dev] = false;
        }
        Settings.Save(); ApplyNow();
    }

    public static void SoundAll()
    {
        lock (Lock) { Settings.AllSound = true; foreach (var k in Settings.Windows.Keys.ToList()) Settings.Muted[k] = false; }
        Settings.Save(); ApplyNow();
    }

    public static void MuteAll()
    {
        lock (Lock) { Settings.AllSound = false; foreach (var k in Settings.Windows.Keys.ToList()) Settings.Muted[k] = true; }
        Settings.Save(); ApplyNow();
    }

    public static void Toggle(string dev)
    {
        lock (Lock) { Settings.AllSound = false; Settings.Muted[dev] = !IsMuted(dev); }
        Settings.Save(); ApplyNow();
    }

    // Push the wanted mute state to each screen's Chrome audio. Run often: new audio appears when a video starts.
    public static void ApplyNow() { Bridge.Push(); }

    public static string ScreenOf(IntPtr hwnd)
    {
        foreach (var kv in Settings.Windows) if (kv.Value == hwnd) return kv.Key;
        return null;
    }
}

class Preset
{
    public string Name;
    public List<Tuple<string, string, bool, int>> Items = new List<Tuple<string, string, bool, int>>(); // screen, app key, muted
}

static class Presets
{
    static string FilePath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiScreen", "presets.txt"); } }
    public static List<Preset> All = new List<Preset>();

    public static void Load()
    {
        All.Clear();
        try
        {
            Preset cur = null;
            foreach (var line in File.ReadAllLines(FilePath))
            {
                var p = line.Split(new[] { '\t' });
                if (p[0] == "P" && p.Length >= 2) { cur = new Preset { Name = p[1] }; All.Add(cur); }
                else if (p[0] == "S" && p.Length >= 4 && cur != null) { int num = 0; if (p.Length >= 5) int.TryParse(p[4], out num); cur.Items.Add(Tuple.Create(p[1], p[2], p[3] == "1", num)); }
            }
        }
        catch { }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            var lines = new List<string>();
            foreach (var pr in All)
            {
                lines.Add("P\t" + pr.Name);
                foreach (var it in pr.Items) lines.Add("S\t" + it.Item1 + "\t" + it.Item2 + "\t" + (it.Item3 ? "1" : "0") + "\t" + it.Item4);
            }
            File.WriteAllLines(FilePath, lines);
        }
        catch { }
    }

    // Snapshot of what's playing right now.
    public static List<Tuple<string, string, bool, int>> Current()
    {
        var list = new List<Tuple<string, string, bool, int>>();
        var order = Screen.AllScreens.OrderBy(s => s.Bounds.Y).ThenBy(s => s.Bounds.X).Select(s => s.DeviceName).ToList();
        foreach (var kv in Settings.Windows.ToList())
        {
            string key;
            if (Audio.IsLive(kv.Key) && Settings.Assign.TryGetValue(kv.Key, out key))
                list.Add(Tuple.Create(kv.Key, key, Audio.IsMuted(kv.Key), order.IndexOf(kv.Key) + 1));
        }
        return list;
    }

    // Windows can rename a monitor after it's unplugged/replugged, so match by name, then by screen number, then any free screen.
    public static List<Tuple<Screen, string, bool>> Resolve(Preset p, List<Screen> screens)
    {
        var res = new List<Tuple<Screen, string, bool>>();
        var used = new HashSet<string>();
        var left = new List<Tuple<string, string, bool, int>>();
        foreach (var it in p.Items)
        {
            var sc = screens.FirstOrDefault(x => x.DeviceName == it.Item1 && !used.Contains(x.DeviceName));
            if (sc != null) { used.Add(sc.DeviceName); res.Add(Tuple.Create(sc, it.Item2, it.Item3)); } else left.Add(it);
        }
        var left2 = new List<Tuple<string, string, bool, int>>();
        foreach (var it in left)
        {
            Screen sc = it.Item4 >= 1 && it.Item4 <= screens.Count ? screens[it.Item4 - 1] : null;
            if (sc != null && !used.Contains(sc.DeviceName)) { used.Add(sc.DeviceName); res.Add(Tuple.Create(sc, it.Item2, it.Item3)); } else left2.Add(it);
        }
        foreach (var it in left2)
        {
            var sc = screens.FirstOrDefault(x => !used.Contains(x.DeviceName));
            if (sc == null) break;
            used.Add(sc.DeviceName); res.Add(Tuple.Create(sc, it.Item2, it.Item3));
        }
        return res;
    }

    public static string Describe(Preset p, Func<string, string> num)
    {
        return string.Join("   ", p.Items.Select(it => { var s = Catalog.FromKey(it.Item2); string nm = num(it.Item1); if (nm == "?" && it.Item4 > 0) nm = it.Item4.ToString(); return nm + ": " + (s != null ? s.Name : "?") + (it.Item3 ? "" : " 🔊"); }));
    }
}

static class Ui
{
    public static readonly Color Bg = Color.FromArgb(22, 14, 38);
    public static readonly Color Panel = Color.FromArgb(38, 26, 62);
    public static readonly Color Accent = Color.FromArgb(160, 110, 255);
    public static readonly Color Dim = Color.FromArgb(170, 160, 195);

    public static GraphicsPath Rounded(Rectangle r, int rad)
    {
        var p = new GraphicsPath(); int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }
}

// Clickable map of the monitors, laid out like Windows has them.
static class Plan
{
    // screen -> app key waiting for Start ("off" = turn this screen off)
    public static Dictionary<string, string> Staged = new Dictionary<string, string>();
    public static bool IsChange(string dev)
    {
        string st; if (!Staged.TryGetValue(dev, out st)) return false;
        string cur; bool live = Audio.IsLive(dev);
        if (st == "off") return live;
        return !(live && Settings.Assign.TryGetValue(dev, out cur) && cur == st);
    }
    public static int Changes(IEnumerable<string> devs) { return devs.Count(IsChange); }
}

class ScreenMap : Control
{
    public List<Screen> Screens;
    public HashSet<string> Selected = new HashSet<string>();
    public event Action SelectionChanged;
    public event Action<string> SpeakerClicked;
    public event Action<string> MuteToggled;
    public event Action<string, Point> ScreenMenu;
    public event Action<string, string> Dropped;   // screen, app key
    string dragOver;
    Dictionary<string, Rectangle> rects = new Dictionary<string, Rectangle>();
    static Rectangle SpeakerRect(Rectangle r) { return new Rectangle(r.Right - 46, r.Y + 6, 40, 32); }

    static void DrawSpeaker(Graphics g, Rectangle r, bool on, Color c)
    {
        using (var br = new SolidBrush(Color.FromArgb(on ? 230 : 120, 0, 0, 0)))
        using (var path = Ui.Rounded(r, 8)) g.FillPath(br, path);
        float x = r.X + 9, cy = r.Y + r.Height / 2f;
        var body = new PointF[] { new PointF(x, cy - 4), new PointF(x + 5, cy - 4), new PointF(x + 11, cy - 10), new PointF(x + 11, cy + 10), new PointF(x + 5, cy + 4), new PointF(x, cy + 4) };
        using (var b = new SolidBrush(on ? Color.FromArgb(90, 230, 120) : Color.FromArgb(200, 200, 200))) g.FillPolygon(b, body);
        if (on)
            using (var p = new Pen(Color.FromArgb(90, 230, 120), 2f))
            { g.DrawArc(p, x + 9, cy - 6, 8, 12, -50, 100); g.DrawArc(p, x + 9, cy - 11, 14, 22, -50, 100); }
        else
            using (var p = new Pen(Color.FromArgb(255, 90, 90), 2.2f))
            { g.DrawLine(p, x + 15, cy - 5, x + 24, cy + 5); g.DrawLine(p, x + 24, cy - 5, x + 15, cy + 5); }
    }

    public ScreenMap()
    {
        DoubleBuffered = true; Cursor = Cursors.Hand; AllowDrop = true;
        Reload();
    }

    public void Reload()
    {
        Screens = Screen.AllScreens.OrderBy(s => s.Bounds.Y).ThenBy(s => s.Bounds.X).ToList();
        Selected.RemoveWhere(d => !Screens.Any(s => s.DeviceName == d));
        Invalidate();
    }

    public int NumberOf(Screen s) { return Screens.IndexOf(s) + 1; }

    void Layout2()
    {
        rects.Clear();
        if (Screens.Count == 0) return;
        int minX = Screens.Min(s => s.Bounds.Left), minY = Screens.Min(s => s.Bounds.Top);
        int maxX = Screens.Max(s => s.Bounds.Right), maxY = Screens.Max(s => s.Bounds.Bottom);
        float scale = Math.Min((Width - 20f) / (maxX - minX), (Height - 20f) / (maxY - minY));
        float offX = (Width - (maxX - minX) * scale) / 2f, offY = (Height - (maxY - minY) * scale) / 2f;
        foreach (var s in Screens)
        {
            var b = s.Bounds;
            var r = new Rectangle((int)(offX + (b.Left - minX) * scale) + 4, (int)(offY + (b.Top - minY) * scale) + 4,
                                  (int)(b.Width * scale) - 8, (int)(b.Height * scale) - 8);
            rects[s.DeviceName] = r;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Layout2();
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(Ui.Bg);
        foreach (var s in Screens)
        {
            var r = rects[s.DeviceName];
            string key; Settings.Assign.TryGetValue(s.DeviceName, out key);
            IntPtr h; bool live = Settings.Windows.TryGetValue(s.DeviceName, out h) && Native.IsBrowserWindow(h);
            var svc = live ? Catalog.FromKey(key) : null;
            bool pending = Plan.IsChange(s.DeviceName);
            string stKey; Plan.Staged.TryGetValue(s.DeviceName, out stKey);
            if (pending) svc = stKey == "off" ? null : Catalog.FromKey(stKey);
            Color fill = svc != null ? svc.Color : Color.FromArgb(46, 34, 72);
            bool sel = Selected.Contains(s.DeviceName);
            bool hover = dragOver == s.DeviceName;
            using (var path = Ui.Rounded(r, 10))
            {
                using (var br = new SolidBrush(pending ? Color.FromArgb(150, fill) : fill)) g.FillPath(br, path);
                if (pending)
                    using (var hb = new HatchBrush(HatchStyle.WideUpwardDiagonal, Color.FromArgb(40, 255, 255, 255), Color.Transparent)) g.FillPath(hb, path);
                Color edge = hover ? Color.FromArgb(255, 210, 90) : sel ? Color.White : pending ? Color.FromArgb(255, 210, 90) : Color.FromArgb(90, 75, 125);
                using (var pen = new Pen(edge, hover || sel ? 4f : pending ? 3f : 2f))
                {
                    if (pending && !hover && !sel) pen.DashStyle = DashStyle.Dash;
                    g.DrawPath(pen, path);
                }
            }
            Color tc = svc != null ? svc.Text : Ui.Dim;
            using (var f1 = new Font("Segoe UI Semibold", 22f))
            using (var f2 = new Font("Segoe UI Semibold", 11f))
            using (var b1 = new SolidBrush(Color.FromArgb(svc != null ? 90 : 120, tc)))
            using (var b2 = new SolidBrush(tc))
            {
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(NumberOf(s).ToString(), f1, b1, new RectangleF(r.X, r.Y, r.Width, r.Height - 22), sf);
                string label = svc != null ? svc.Name : "Off";
                if (pending) label = (stKey == "off" ? "Turn off" : label) + "  ·  ready";
                g.DrawString(label, f2, b2, new RectangleF(r.X, r.Bottom - 30, r.Width, 24), sf);
            }
            if (live && !pending) DrawSpeaker(g, SpeakerRect(r), !Audio.IsMuted(s.DeviceName), tc);
            if (live && !pending && !Audio.IsMuted(s.DeviceName))
                using (var p = new Pen(Color.FromArgb(90, 230, 120), 4f)) g.DrawLine(p, r.X + 12, r.Bottom - 4, r.Right - 12, r.Bottom - 4);
            if (sel)
                using (var f3 = new Font("Segoe UI", 9f, FontStyle.Bold)) g.DrawString("✓", f3, Brushes.White, r.X + 8, r.Y + 6);
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        foreach (var kv in rects)
            if (kv.Value.Contains(e.Location))
            {
                bool live = Audio.IsLive(kv.Key);
                if (e.Button == MouseButtons.Right) { if (ScreenMenu != null) ScreenMenu(kv.Key, e.Location); return; }
                if (live && SpeakerRect(kv.Value).Contains(e.Location)) { if (SpeakerClicked != null) SpeakerClicked(kv.Key); return; }
                if (!Selected.Remove(kv.Key)) Selected.Add(kv.Key);
                Invalidate(); if (SelectionChanged != null) SelectionChanged();
                return;
            }
    }

    string HitScreen(Point clientPt)
    {
        foreach (var kv in rects) if (kv.Value.Contains(clientPt)) return kv.Key;
        return null;
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        string dev = e.Data.GetDataPresent(typeof(string)) ? HitScreen(PointToClient(new Point(e.X, e.Y))) : null;
        e.Effect = dev != null ? DragDropEffects.Copy : DragDropEffects.None;
        if (dev != dragOver) { dragOver = dev; Invalidate(); }
    }

    protected override void OnDragLeave(EventArgs e) { base.OnDragLeave(e); dragOver = null; Invalidate(); }

    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        string dev = HitScreen(PointToClient(new Point(e.X, e.Y)));
        dragOver = null;
        var key = e.Data.GetData(typeof(string)) as string;
        if (dev != null && key != null && Dropped != null) Dropped(dev, key);
        Invalidate();
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }
}

class Prompt : Form
{
    public TextBox Box;
    public Prompt(string title, string initial, string okText = "Open")
    {
        Text = title; FormBorderStyle = FormBorderStyle.FixedDialog; StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = MinimizeBox = false; BackColor = Ui.Bg; ForeColor = Color.White; Font = new Font("Segoe UI", 11f);
        ClientSize = new Size(440, 110);
        Box = new TextBox { Text = initial, Location = new Point(16, 18), Width = 408, BackColor = Ui.Panel, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
        var ok = new Button { Text = okText, DialogResult = DialogResult.OK, Location = new Point(334, 60), Size = new Size(90, 34), FlatStyle = FlatStyle.Flat, BackColor = Ui.Accent };
        ok.FlatAppearance.BorderSize = 0;
        Controls.Add(Box); Controls.Add(ok); AcceptButton = ok;
    }
}

class MainForm : Form
{
    ScreenMap map;
    Label status, hint;
    List<Control> busy = new List<Control>();
    CheckBox fsBox, followBox, topBox;
    Button startBtn, helperBtn;
    NotifyIcon tray;
    FlowLayoutPanel favPanel;
    ToolTip favTip;
    MenuItem trayFavs;
    bool working, exiting, trayTipShown;
    IntPtr lastFg = IntPtr.Zero;

    public MainForm()
    {
        Text = "MultiScreen  v" + Updater.Version;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Ui.Bg; ForeColor = Color.White; Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        if (Program.StartHidden) { Opacity = 0; ShowInTaskbar = false; Load += (s, e) => BeginInvoke(new Action(() => { Hide(); Opacity = 1; ShowInTaskbar = true; })); }

        int W = 880, pad = 24;
        var titleLbl = new Label { Text = "MultiScreen", Font = new Font("Segoe UI Semibold", 22f), AutoSize = true, Location = new Point(pad - 2, 14) };
        Controls.Add(titleLbl);
        Controls.Add(new Label { Text = "v" + Updater.Version, Font = new Font("Segoe UI Semibold", 10f), ForeColor = Ui.Accent, AutoSize = true, Location = new Point(titleLbl.Right + 4, 30) });

        fsBox = new CheckBox { Text = "Fullscreen", Checked = Settings.FullScreen, AutoSize = true, Location = new Point(W - 130, 28), ForeColor = Ui.Dim };
        fsBox.CheckedChanged += (s, e) => { Settings.FullScreen = fsBox.Checked; Settings.Save(); };
        Controls.Add(fsBox);
        var remoteBtn = new Button { Text = "📱  Phone remote", Location = new Point(300, 22), Size = new Size(160, 34), FlatStyle = FlatStyle.Flat, BackColor = Ui.Panel, ForeColor = Color.White, Cursor = Cursors.Hand, Font = new Font("Segoe UI Semibold", 10f) };
        remoteBtn.FlatAppearance.BorderSize = 0; remoteBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(70, 52, 108);
        remoteBtn.Click += (s, e) => OpenRemotePairing();
        Controls.Add(remoteBtn);
        Remote.Form = this;
        topBox = new CheckBox { Text = "Keep panel on top", Checked = Settings.OnTop, AutoSize = true, Location = new Point(W - 290, 28), ForeColor = Ui.Dim };
        topBox.CheckedChanged += (s, e) => { Settings.OnTop = topBox.Checked; TopMost = topBox.Checked; Settings.Save(); };
        Controls.Add(topBox);
        TopMost = Settings.OnTop;

        // ---- screens ----
        map = new ScreenMap { Location = new Point(pad, 66), Size = new Size(W - pad * 2 - 182, 300) };
        map.SelectionChanged += UpdateHint;
        map.SpeakerClicked += dev => { Audio.Solo(dev); map.Invalidate(); status.Text = "Sound on screen " + Num(dev) + " only."; };
        map.MuteToggled += dev => { Audio.Toggle(dev); map.Invalidate(); status.Text = "Screen " + Num(dev) + (Audio.IsMuted(dev) ? " muted." : " sound on."); };
        map.Dropped += (dev, key) =>
        {
            if (key == "custom") { var c = AskUrl(); if (c == null) return; key = c.Key; }
            Stage(new[] { dev }, key);
        };
        map.ScreenMenu += (dev, pt) =>
        {
            var cm = new ContextMenu();
            bool live = Audio.IsLive(dev);
            var hear = cm.MenuItems.Add("Hear only this screen", (s, e) => { Audio.Solo(dev); map.Invalidate(); status.Text = "Sound on screen " + Num(dev) + " only."; });
            hear.Enabled = live;
            var mute = cm.MenuItems.Add(Audio.IsMuted(dev) ? "Unmute" : "Mute", (s, e) => { Audio.Toggle(dev); map.Invalidate(); });
            mute.Enabled = live;
            cm.MenuItems.Add("-");
            var clr = cm.MenuItems.Add("Undo planned change", (s, e) => { Plan.Staged.Remove(dev); RefreshPlan(); });
            clr.Enabled = Plan.Staged.ContainsKey(dev);
            var off = cm.MenuItems.Add("Plan: turn this screen off", (s, e) => Stage(new[] { dev }, "off"));
            off.Enabled = live;
            var now = cm.MenuItems.Add("Turn off now", (s, e) => { var sc = map.Screens.First(x => x.DeviceName == dev); Launcher.CloseOn(sc); Plan.Staged.Remove(dev); RefreshPlan(); });
            now.Enabled = live;
            cm.Show(map, pt);
        };
        Controls.Add(map);

        int bx = W - pad - 172, by = 66;
        startBtn = new Button { Text = "▶  Start", Location = new Point(bx, by), Size = new Size(172, 54), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(40, 160, 80), ForeColor = Color.White, Cursor = Cursors.Hand, Font = new Font("Segoe UI Semibold", 15f) };
        startBtn.FlatAppearance.BorderSize = 0; startBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(60, 190, 100);
        startBtn.Click += (s, e) => StartPlan();
        Controls.Add(startBtn); busy.Add(startBtn);
        by += 64;
        AddSide("🔊  Sound on all", Color.FromArgb(30, 110, 60), ref bx, ref by, () => { Audio.SoundAll(); map.Invalidate(); status.Text = "Sound on all screens."; });
        AddSide("🔇  Mute all", Color.FromArgb(120, 36, 46), ref bx, ref by, () => { Audio.MuteAll(); map.Invalidate(); status.Text = "All screens muted."; });
        by += 6;
        AddSide("Clear plan", Ui.Panel, ref bx, ref by, () => { Plan.Staged.Clear(); map.Selected.Clear(); RefreshPlan(); status.Text = "Plan cleared."; });
        AddSide("Relaunch last setup", Ui.Panel, ref bx, ref by, RelaunchLayout);
        AddSide("Turn off all", Ui.Panel, ref bx, ref by, () =>
        {
            int n = Launcher.CloseAll(); map.Invalidate();
            status.Text = n == 0 ? "Nothing was playing." : "Closed " + n + " window" + (n == 1 ? "" : "s") + ".";
        });

        followBox = new CheckBox { Text = "Sound follows the screen I click (like YouTube TV multiview)", Checked = Settings.FollowClick, AutoSize = true, Location = new Point(pad, 374), ForeColor = Color.White };
        followBox.CheckedChanged += (s, e) => { Settings.FollowClick = followBox.Checked; Settings.Save(); };
        Controls.Add(followBox);
        helperBtn = new Button { Location = new Point(W - pad - 300, 368), Size = new Size(300, 30), FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, Font = new Font("Segoe UI Semibold", 9.5f) };
        helperBtn.FlatAppearance.BorderSize = 0;
        helperBtn.Click += (s, e) => SetupHelper();
        Controls.Add(helperBtn);
        UpdateHelper();

        hint = new Label { AutoSize = false, Location = new Point(pad, 400), Size = new Size(W - pad * 2, 22), ForeColor = Ui.Dim };
        Controls.Add(hint);

        // ---- app tiles ----
        int cols = 4, gap = 14, tw = (W - pad * 2 - gap * (cols - 1)) / cols, th = 86;
        favPanel = new FlowLayoutPanel { Location = new Point(pad - 3, 426), Size = new Size(W - pad * 2 + 6, 46), WrapContents = false, AutoScroll = true, BackColor = Ui.Bg };
        Controls.Add(favPanel);
        favTip = new ToolTip();

        int ty = 482, i = 0;
        foreach (var svc in Catalog.All)
        {
            var copy = svc;
            AddTile(svc.Name, svc.Color, svc.Text, new Rectangle(pad + (i % cols) * (tw + gap), ty + (i / cols) * (th + gap), tw, th), () => Stage(Targets().Select(x => x.DeviceName), copy.Key), copy.Key);
            i++;
        }
        AddTile("+  Any website", Ui.Panel, Ui.Dim, new Rectangle(pad + (i % cols) * (tw + gap), ty + (i / cols) * (th + gap), tw, th), () =>
        {
            var c = AskUrl(); if (c != null) Stage(Targets().Select(x => x.DeviceName), c.Key);
        }, "custom");
        i++;
        int rows = (i + cols - 1) / cols;
        int bottom = ty + rows * (th + gap);

        var keys = new Label { AutoSize = false, Location = new Point(pad, bottom), Size = new Size(W - pad * 2, 22), ForeColor = Ui.Dim,
            Text = "Hotkeys (work while watching):  Ctrl+Alt+1-4 = sound to that screen   ·   Ctrl+Alt+A = sound on all   ·   Ctrl+Alt+M = mute all" };
        Controls.Add(keys);
        status = new Label { AutoSize = false, Location = new Point(pad, bottom + 24), Size = new Size(W - pad * 2, 24), ForeColor = Color.FromArgb(150, 220, 160) };
        status.Text = Screen.AllScreens.Length + " screens detected. Drag apps onto the screens, then press ▶ Start.";
        Controls.Add(status);
        ClientSize = new Size(W, bottom + 56);
        RefreshPlan();

        // ---- tray icon so audio switching + hotkeys keep working when the window is closed ----
        tray = new NotifyIcon { Icon = Icon, Text = "MultiScreen v" + Updater.Version, Visible = true };
        var menu = new ContextMenu();
        menu.MenuItems.Add("Open MultiScreen", (s, e) => ShowPanel());
        menu.MenuItems.Add("Phone remote…", (s, e) => OpenRemotePairing());
        menu.MenuItems.Add("Check for updates", (s, e) => CheckForUpdate(true));
        menu.MenuItems.Add("Sound on all", (s, e) => { Audio.SoundAll(); map.Invalidate(); });
        menu.MenuItems.Add("Mute all", (s, e) => { Audio.MuteAll(); map.Invalidate(); });
        trayFavs = new MenuItem("Favorites");
        menu.MenuItems.Add(trayFavs);
        menu.MenuItems.Add("-");
        menu.MenuItems.Add("Exit", (s, e) => { exiting = true; tray.Visible = false; Application.Exit(); });
        tray.ContextMenu = menu;
        tray.DoubleClick += (s, e) => ShowPanel();

        RefreshFavorites();

        // auto-update: check shortly after starting, then every 3 hours
        var updTimer = new System.Windows.Forms.Timer { Interval = 20000 };
        updTimer.Tick += (s, e) => { updTimer.Interval = 3 * 60 * 60 * 1000; CheckForUpdate(false); };
        updTimer.Start();
        if (Program.JustUpdated) status.Text = "Updated to v" + Updater.Version + ".";

        // monitors plugged in / unplugged / rearranged: pick up the new layout right away
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) =>
        {
            if (IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                map.Reload();
                foreach (var d in Plan.Staged.Keys.ToList()) if (!map.Screens.Any(x => x.DeviceName == d)) Plan.Staged.Remove(d);
                RefreshPlan();
                status.Text = "Screens changed: " + map.Screens.Count + " detected.";
            }));
        };

        // re-apply mute states (new audio appears whenever a video starts) + refresh the map
        var audioTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        audioTimer.Tick += (s, e) => { Audio.ApplyNow(); UpdateHelper(); if (!working && Visible) map.Invalidate(); };
        audioTimer.Start();

        // sound follows the stream window you click on
        var followTimer = new System.Windows.Forms.Timer { Interval = 250 };
        followTimer.Tick += (s, e) =>
        {
            IntPtr fg;
            try { fg = Native.GetForegroundWindow(); } catch { return; }
            if (fg == lastFg) return;
            lastFg = fg;
            if (working || !followBox.Checked) return;
            string dev = Audio.ScreenOf(fg);
            if (dev == null) return;
            bool othersHeard = Settings.Windows.Keys.Any(k => k != dev && Audio.IsLive(k) && !Audio.IsMuted(k));
            if (Audio.IsMuted(dev) || othersHeard) { Audio.Solo(dev); map.Invalidate(); status.Text = "Sound on screen " + Num(dev) + "."; }
        };
        followTimer.Start();
    }

    string Num(string dev) { var s = map.Screens.FirstOrDefault(x => x.DeviceName == dev); return s == null ? "?" : map.NumberOf(s).ToString(); }

    // ---------- called by the phone / other-PC remote (always on this window's thread) ----------
    public string RemoteState()
    {
        var scr = map.Screens;
        int minX = scr.Min(s => s.Bounds.Left), minY = scr.Min(s => s.Bounds.Top);
        int maxX = scr.Max(s => s.Bounds.Right), maxY = scr.Max(s => s.Bounds.Bottom);
        double W = Math.Max(1, maxX - minX), H = Math.Max(1, maxY - minY);
        var sb = new StringBuilder("{\"aspect\":" + Json.F(H / W) + ",\"busy\":" + (working ? "true" : "false") +
                                   ",\"helper\":" + (Bridge.Connected ? "true" : "false") + ",\"screens\":[");
        for (int i = 0; i < scr.Count; i++)
        {
            var s = scr[i]; string dev = s.DeviceName;
            bool live = Audio.IsLive(dev);
            string key; Settings.Assign.TryGetValue(dev, out key);
            var svc = live ? Catalog.FromKey(key) : null;
            if (i > 0) sb.Append(',');
            sb.Append("{\"n\":" + (i + 1) + ",\"x\":" + Json.F((s.Bounds.Left - minX) / W) + ",\"y\":" + Json.F((s.Bounds.Top - minY) / H) +
                      ",\"w\":" + Json.F(s.Bounds.Width / W) + ",\"h\":" + Json.F(s.Bounds.Height / H) +
                      ",\"live\":" + (live ? "true" : "false") + ",\"muted\":" + (Audio.IsMuted(dev) ? "true" : "false") +
                      ",\"app\":" + Json.S(svc != null ? svc.Name : null) +
                      ",\"color\":" + (svc != null ? Json.C(svc.Color) : "null") + ",\"text\":" + (svc != null ? Json.C(svc.Text) : "null") + "}");
        }
        sb.Append("],\"apps\":[");
        sb.Append(string.Join(",", Catalog.All.Select(a => "{\"key\":" + Json.S(a.Key) + ",\"name\":" + Json.S(a.Name) + ",\"color\":" + Json.C(a.Color) + ",\"text\":" + Json.C(a.Text) + "}")));
        sb.Append("],\"favorites\":[" + string.Join(",", Presets.All.Select(p => Json.S(p.Name))) + "]}");
        return sb.ToString();
    }

    List<Screen> RemoteScreens(Dictionary<string, string> q)
    {
        string v; q.TryGetValue("screens", out v);
        if (string.IsNullOrEmpty(v) || v == "all") return map.Screens.ToList();
        var list = new List<Screen>();
        foreach (var part in v.Split(','))
        {
            int n; if (int.TryParse(part, out n) && n >= 1 && n <= map.Screens.Count) list.Add(map.Screens[n - 1]);
        }
        return list;
    }

    static string Res(bool ok, string msg) { return "{\"ok\":" + (ok ? "true" : "false") + ",\"msg\":" + Json.S(msg) + "}"; }

    public string RemoteDo(Dictionary<string, string> q)
    {
        string a; q.TryGetValue("a", out a);
        var screens = RemoteScreens(q);
        string nums = string.Join(", ", screens.Select(s => map.NumberOf(s).ToString()));
        string result;
        switch (a)
        {
            case "open":
                {
                    if (working) return Res(false, "Still opening the last request…");
                    string key; q.TryGetValue("app", out key);
                    string url; q.TryGetValue("url", out url);
                    Service svc = null;
                    if (!string.IsNullOrEmpty(url))
                    {
                        if (!url.StartsWith("http")) url = "https://" + url;
                        Uri u; if (Uri.TryCreate(url, UriKind.Absolute, out u)) svc = Catalog.Custom(url);
                    }
                    else svc = Catalog.Find(key ?? "");
                    if (svc == null) return Res(false, "Unknown app.");
                    if (screens.Count == 0) return Res(false, "Pick a screen first.");
                    foreach (var s in screens) Plan.Staged.Remove(s.DeviceName);
                    RunJobs(screens.Select(s => Tuple.Create(s, svc)).ToList(), null, null, false);
                    result = Res(true, "Opening " + svc.Name + " on screen " + nums + "…");
                    break;
                }
            case "solo":
                if (screens.Count != 1 || !Audio.IsLive(screens[0].DeviceName)) return Res(false, "Nothing playing there.");
                Audio.Solo(screens[0].DeviceName); result = Res(true, "Sound on screen " + nums + ".");
                break;
            case "toggle":
                if (screens.Count != 1 || !Audio.IsLive(screens[0].DeviceName)) return Res(false, "Nothing playing there.");
                Audio.Toggle(screens[0].DeviceName);
                result = Res(true, "Screen " + nums + (Audio.IsMuted(screens[0].DeviceName) ? " muted." : " sound on."));
                break;
            case "soundall": Audio.SoundAll(); result = Res(true, "Sound on all screens."); break;
            case "muteall": Audio.MuteAll(); result = Res(true, "All screens muted."); break;
            case "off":
                foreach (var s in screens) { Launcher.CloseOn(s); Plan.Staged.Remove(s.DeviceName); }
                result = Res(true, "Turned off screen " + nums + ".");
                break;
            case "alloff":
                { int n = Launcher.CloseAll(); Plan.Staged.Clear(); result = Res(true, n == 0 ? "Nothing was playing." : "Turned everything off."); break; }
            case "fav":
                {
                    if (working) return Res(false, "Still opening the last request…");
                    string name; q.TryGetValue("name", out name);
                    var p = Presets.All.FirstOrDefault(x => x.Name == name);
                    if (p == null) return Res(false, "Favorite not found.");
                    LaunchFavorite(p, false);
                    result = Res(true, "Starting \"" + p.Name + "\"…");
                    break;
                }
            default: return Res(false, "Unknown command.");
        }
        status.Text = "Remote: " + result.Substring(result.IndexOf("\"msg\":") + 7).TrimEnd('}', '"');
        RefreshPlan();
        return result;
    }

    void OpenRemotePairing()
    {
        if (!Remote.Running)
        {
            MessageBox.Show(this, "The remote couldn't start (port " + Remote.Port + " is busy). Restart your PC and try again.", "MultiScreen");
            return;
        }
        try { Process.Start(new ProcessStartInfo("http://localhost:" + Remote.Port + "/pair") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "MultiScreen"); }
    }

    string pendingUpdate;

    void CheckForUpdate(bool manual)
    {
        if (manual) status.Text = "Checking for updates…";
        var t = new Thread(() =>
        {
            string path = pendingUpdate ?? Updater.CheckAndDownload();
            BeginInvoke(new Action(() =>
            {
                if (path == null) { if (manual) { status.Text = Updater.Status; ShowPanel(); } return; }
                pendingUpdate = path;
                TryApplyUpdate();
            }));
        }) { IsBackground = true };
        t.Start();
    }

    void TryApplyUpdate()
    {
        if (pendingUpdate == null) return;
        if (working) { var w = new System.Windows.Forms.Timer { Interval = 5000 }; w.Tick += (s, e) => { w.Stop(); w.Dispose(); TryApplyUpdate(); }; w.Start(); return; }
        try
        {
            Settings.Save();
            bool hidden = !Visible || WindowState == FormWindowState.Minimized;
            Updater.Apply(pendingUpdate, hidden, Program.single);
            exiting = true; tray.Visible = false;
            Application.Exit();
        }
        catch (Exception ex) { status.Text = "Couldn't install the update: " + ex.Message; pendingUpdate = null; }
    }

    void UpdateHelper()
    {
        bool ok = Bridge.Connected;
        helperBtn.Text = ok ? "✓  Chrome sound helper connected" : "⚠  Set up Chrome sound helper (one time)";
        helperBtn.BackColor = ok ? Color.FromArgb(28, 70, 44) : Color.FromArgb(150, 100, 20);
        helperBtn.ForeColor = Color.White;
    }

    void SetupHelper()
    {
        Helper.Write();
        bool edge = Launcher.BrowserExe.ToLowerInvariant().Contains("msedge");
        try { Clipboard.SetText(Helper.Dir); } catch { }
        try { Process.Start(new ProcessStartInfo(Launcher.BrowserExe, edge ? "edge://extensions" : "chrome://extensions") { UseShellExecute = false }); } catch { }
        MessageBox.Show(this,
            "One-time setup so MultiScreen can mute each screen in your normal Chrome:\n\n" +
            "1.  On the Extensions page that just opened, turn on \"Developer mode\" (top right).\n" +
            "2.  Click \"Load unpacked\".\n" +
            "3.  In the folder box, press Ctrl+V (the folder is already copied) and click \"Select Folder\".\n\n" +
            "Folder:\n" + Helper.Dir + "\n\n" +
            "The button in MultiScreen turns green when it's connected.",
            "Set up Chrome sound helper", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    void ShowPanel() { Show(); WindowState = FormWindowState.Normal; Activate(); try { Native.Focus(Handle); } catch { } }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        const uint MOD = 0x0001 | 0x0002 | 0x4000; // Alt + Ctrl, no repeat
        try
        {
            for (int n = 1; n <= 8; n++) Native.RegisterHotKey(Handle, n, MOD, (uint)(0x30 + n));
            Native.RegisterHotKey(Handle, 20, MOD, 0x41); // A
            Native.RegisterHotKey(Handle, 21, MOD, 0x4D); // M
        }
        catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (Program.ShowMsg != 0 && m.Msg == (int)Program.ShowMsg) { ShowPanel(); return; }
        if (m.Msg == 0x0312)
        {
            int id = m.WParam.ToInt32();
            if (id >= 1 && id <= 8 && id <= map.Screens.Count)
            {
                string dev = map.Screens[id - 1].DeviceName;
                if (Audio.IsLive(dev)) { Audio.Solo(dev); status.Text = "Sound on screen " + id + "."; }
            }
            else if (id == 20) { Audio.SoundAll(); status.Text = "Sound on all screens."; }
            else if (id == 21) { Audio.MuteAll(); status.Text = "All screens muted."; }
            map.Invalidate();
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true; Hide();
            if (!trayTipShown) { tray.ShowBalloonTip(4000, "MultiScreen is still running", "It keeps controlling sound + hotkeys. Right-click the tray icon → Exit to quit.", ToolTipIcon.Info); trayTipShown = true; }
            return;
        }
        tray.Visible = false;
        base.OnFormClosing(e);
    }

    void AddSide(string text, Color bg, ref int x, ref int y, Action a)
    {
        var b = new Button { Text = text, Location = new Point(x, y), Size = new Size(172, 36), FlatStyle = FlatStyle.Flat, BackColor = bg, ForeColor = Color.White, Cursor = Cursors.Hand };
        b.FlatAppearance.BorderSize = 0; b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(bg, 0.25f);
        b.Click += (s, e) => a();
        Controls.Add(b); busy.Add(b); y += 41;
    }

    void AddTile(string text, Color bg, Color fg, Rectangle r, Action a, string dragKey = null)
    {
        var b = new Button { Text = text, Bounds = r, FlatStyle = FlatStyle.Flat, BackColor = bg, ForeColor = fg, Cursor = Cursors.Hand, Font = new Font("Segoe UI Semibold", 15f) };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(bg, 0.3f);
        b.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(bg, 0.1f);
        b.Region = new Region(Ui.Rounded(new Rectangle(0, 0, r.Width, r.Height), 14));
        b.Click += (s, e) => a();
        if (dragKey != null)
        {
            Point down = Point.Empty; bool armed = false;
            b.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) { down = e.Location; armed = true; } };
            b.MouseUp += (s, e) => armed = false;
            b.MouseMove += (s, e) =>
            {
                if (!armed || e.Button != MouseButtons.Left) return;
                if (Math.Abs(e.X - down.X) + Math.Abs(e.Y - down.Y) < 8) return;
                armed = false;
                b.DoDragDrop(dragKey, DragDropEffects.Copy);
            };
        }
        Controls.Add(b); busy.Add(b);
    }

    Service AskUrl()
    {
        using (var p = new Prompt("Open a website", "https://", "OK"))
        {
            if (p.ShowDialog(this) != DialogResult.OK) return null;
            string u = p.Box.Text.Trim(); if (!u.StartsWith("http")) u = "https://" + u;
            Uri parsed; if (!Uri.TryCreate(u, UriKind.Absolute, out parsed)) { status.Text = "That doesn't look like a web address."; return null; }
            return Catalog.Custom(u);
        }
    }

    void Stage(IEnumerable<string> devs, string key)
    {
        var list = devs.ToList();
        foreach (var d in list) Plan.Staged[d] = key;
        map.Selected.Clear();
        RefreshPlan();
        var svc = key == "off" ? null : Catalog.FromKey(key);
        status.Text = (svc != null ? svc.Name : "Off") + " planned for screen " + string.Join(", ", list.Select(Num)) + ".  Press ▶ Start when ready.";
    }

    void RefreshPlan()
    {
        int n = Plan.Changes(map.Screens.Select(x => x.DeviceName));
        startBtn.Text = n > 0 ? "▶  Start (" + n + ")" : "▶  Start";
        startBtn.BackColor = n > 0 ? Color.FromArgb(40, 160, 80) : Color.FromArgb(40, 90, 60);
        UpdateHint();
        map.Invalidate();
    }

    void StartPlan()
    {
        var jobs = new List<Tuple<Screen, Service>>();
        int offs = 0;
        foreach (var scr in map.Screens)
        {
            if (!Plan.IsChange(scr.DeviceName)) continue;
            string key = Plan.Staged[scr.DeviceName];
            if (key == "off") { Launcher.CloseOn(scr); offs++; continue; }
            var svc = Catalog.FromKey(key); if (svc != null) jobs.Add(Tuple.Create(scr, svc));
        }
        Plan.Staged.Clear();
        if (jobs.Count == 0)
        {
            RefreshPlan();
            status.Text = offs > 0 ? "Turned off " + offs + " screen" + (offs == 1 ? "" : "s") + "." : "Nothing to start. Drag apps onto the screens first.";
            return;
        }
        RunJobs(jobs);
    }

    List<Screen> Targets()
    {
        var sel = map.Screens.Where(s => map.Selected.Contains(s.DeviceName)).ToList();
        return sel.Count > 0 ? sel : map.Screens;
    }

    void UpdateHint()
    {
        int n = map.Selected.Count;
        hint.Text = n == 0 ? "Drag an app onto a screen, then press ▶ Start.   Speaker icon = hear that screen  ·  right-click a screen for more."
                           : "Selected: screen " + string.Join(", ", map.Screens.Where(s => map.Selected.Contains(s.DeviceName)).Select(s => map.NumberOf(s).ToString())) + ".  Now click an app to plan it there.";
    }

    void RefreshFavorites()
    {
        favPanel.Controls.Clear();
        var save = new Button { Text = "★  Save current", AutoSize = false, Size = new Size(150, 38), FlatStyle = FlatStyle.Flat, BackColor = Ui.Accent, ForeColor = Color.White, Cursor = Cursors.Hand, Font = new Font("Segoe UI Semibold", 10.5f), Margin = new Padding(3, 3, 10, 3) };
        save.FlatAppearance.BorderSize = 0;
        save.Click += (s, e) => SaveFavorite(null);
        favPanel.Controls.Add(save);

        if (Presets.All.Count == 0)
            favPanel.Controls.Add(new Label { Text = "Set up your screens, then Save current to make a one-click favorite.", AutoSize = true, ForeColor = Ui.Dim, Margin = new Padding(4, 12, 4, 4) });

        trayFavs.MenuItems.Clear();
        foreach (var pr in Presets.All)
        {
            var p = pr;
            var b = new Button { Text = "★ " + p.Name, AutoSize = true, MinimumSize = new Size(110, 38), FlatStyle = FlatStyle.Flat, BackColor = Ui.Panel, ForeColor = Color.FromArgb(255, 210, 90), Cursor = Cursors.Hand, Font = new Font("Segoe UI Semibold", 10.5f), Margin = new Padding(3), Padding = new Padding(8, 0, 8, 0) };
            b.FlatAppearance.BorderSize = 0; b.FlatAppearance.MouseOverBackColor = Color.FromArgb(70, 52, 108);
            b.Click += (s, e) => LaunchFavorite(p);
            var cm = new ContextMenu();
            cm.MenuItems.Add("Update with what's playing now", (s, e) => SaveFavorite(p));
            cm.MenuItems.Add("Rename", (s, e) =>
            {
                using (var dlg = new Prompt("Rename favorite", p.Name, "Save"))
                    if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Box.Text.Trim() != "") { p.Name = dlg.Box.Text.Trim().Replace("\t", " "); Presets.Save(); RefreshFavorites(); }
            });
            cm.MenuItems.Add("Delete", (s, e) =>
            {
                if (MessageBox.Show(this, "Delete favorite \"" + p.Name + "\"?", "MultiScreen", MessageBoxButtons.YesNo) == DialogResult.Yes)
                { Presets.All.Remove(p); Presets.Save(); RefreshFavorites(); }
            });
            b.ContextMenu = cm;
            favTip.SetToolTip(b, Presets.Describe(p, Num) + "\nRight-click to update, rename, or delete.");
            favPanel.Controls.Add(b);
            trayFavs.MenuItems.Add(p.Name, (s, e) => LaunchFavorite(p));
        }
        trayFavs.Enabled = Presets.All.Count > 0;
    }

    void SaveFavorite(Preset existing)
    {
        var items = Presets.Current();
        if (items.Count == 0) { status.Text = "Nothing is playing yet. Put apps on your screens first, then save."; return; }
        if (existing == null)
        {
            string suggestion = string.Join(" + ", items.Select(it => { var s = Catalog.FromKey(it.Item2); return s != null ? s.Name : "?"; }).Distinct());
            using (var dlg = new Prompt("Name this favorite", suggestion, "Save"))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string name = dlg.Box.Text.Trim().Replace("\t", " ");
                if (name == "") name = "Favorite " + (Presets.All.Count + 1);
                existing = Presets.All.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (existing == null) { existing = new Preset { Name = name }; Presets.All.Add(existing); }
            }
        }
        existing.Items = items;
        Presets.Save();
        RefreshFavorites();
        status.Text = "Saved favorite \"" + existing.Name + "\".";
    }

    void LaunchFavorite(Preset p, bool showPanel = true)
    {
        var jobs = new List<Tuple<Screen, Service>>();
        var mutes = new Dictionary<string, bool>();
        foreach (var it in Presets.Resolve(p, map.Screens))
        {
            var scr = it.Item1; string dev = scr.DeviceName;
            var svc = Catalog.FromKey(it.Item2);
            if (svc == null) continue;
            mutes[dev] = it.Item3;
            string cur;
            bool alreadyThere = Audio.IsLive(dev) && Settings.Assign.TryGetValue(dev, out cur) && cur == it.Item2;
            if (!alreadyThere) jobs.Add(Tuple.Create(scr, svc));
        }
        if (mutes.Count == 0) { status.Text = "Those screens aren't connected right now."; return; }
        Plan.Staged.Clear();
        // a favorite is the whole wall: screens that weren't part of it get turned off
        foreach (var dev in Settings.Windows.Keys.ToList())
            if (!mutes.ContainsKey(dev) && Audio.IsLive(dev)) { var sc = map.Screens.FirstOrDefault(x => x.DeviceName == dev); if (sc != null) Launcher.CloseOn(sc); }
        foreach (var kv in mutes) Settings.Muted[kv.Key] = kv.Value;
        Settings.AllSound = mutes.Count > 1 && mutes.Values.All(m => !m);
        Settings.Save();
        if (jobs.Count == 0) { Audio.ApplyNow(); map.Invalidate(); status.Text = "\"" + p.Name + "\" is already on."; return; }
        RunJobs(jobs, mutes, p.Name, showPanel);
    }

    void Launch(Service svc) { RunJobs(Targets().Select(s => Tuple.Create(s, svc)).ToList()); }

    void RelaunchLayout()
    {
        var jobs = new List<Tuple<Screen, Service>>();
        foreach (var s in map.Screens)
        {
            string k; if (!Settings.Assign.TryGetValue(s.DeviceName, out k)) continue;
            var svc = Catalog.FromKey(k); if (svc != null) jobs.Add(Tuple.Create(s, svc));
        }
        if (jobs.Count == 0) { status.Text = "No saved setup yet. Put apps on screens first."; return; }
        RunJobs(jobs);
    }

    void RunJobs(List<Tuple<Screen, Service>> jobs, Dictionary<string, bool> mutes = null, string label = null, bool showPanel = true)
    {
        if (working) return;
        working = true;
        bool fs = fsBox.Checked;
        foreach (var c in busy) c.Enabled = false;
        favPanel.Enabled = false;
        status.Text = label != null ? "Opening \"" + label + "\"..." : "Opening...";

        var t = new Thread(() =>
        {
            int ok = 0; string err = null;
            try
            {
                foreach (var j in jobs)
                {
                    if (Launcher.OpenOn(j.Item1, j.Item2, fs) != IntPtr.Zero) ok++;
                    bool m; if (mutes != null && mutes.TryGetValue(j.Item1.DeviceName, out m)) { Settings.Muted[j.Item1.DeviceName] = m; Settings.Save(); }
                    Audio.ApplyNow();
                }
            }
            catch (Exception ex) { err = ex.Message; }
            BeginInvoke(new Action(() =>
            {
                if (showPanel) ShowPanel();
                lastFg = Native.GetForegroundWindow();
                working = false;
                foreach (var c in busy) c.Enabled = true;
                favPanel.Enabled = true;
                RefreshPlan();
                map.Selected.Clear(); UpdateHint(); map.Invalidate();
                status.Text = err ?? ("Opened on " + ok + " screen" + (ok == 1 ? "" : "s") + ".  ");
            }));
        });
        t.IsBackground = true; t.SetApartmentState(ApartmentState.STA); t.Start();
    }
}

static class Program
{
    public static uint ShowMsg;
    public static System.Threading.Mutex single;
    public static bool StartHidden, JustUpdated;

    static void Report(Exception ex)
    {
        string log = "";
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiScreen");
            Directory.CreateDirectory(dir);
            log = Path.Combine(dir, "error.log");
            File.AppendAllText(log, DateTime.Now + "\r\n" + ex + "\r\n\r\n");
        }
        catch { }
        MessageBox.Show("MultiScreen hit an error:\n\n" + ex.GetType().Name + ": " + ex.Message +
            (log != "" ? "\n\nDetails saved to:\n" + log : ""), "MultiScreen", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    [STAThread]
    static void Main(string[] args)
    {
        Application.ThreadException += (s, e) => Report(e.Exception);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        AppDomain.CurrentDomain.UnhandledException += (s, e) => { var ex = e.ExceptionObject as Exception; if (ex != null) Report(ex); };
        try { Run(args); } catch (Exception ex) { Report(ex); }
    }

    static void Run(string[] args)
    {
        Native.DpiAware();
        Settings.Load();
        Presets.Load();

        JustUpdated = args.Contains("--updated");
        StartHidden = args.Contains("--tray");
        args = args.Where(a => a != "--updated" && a != "--tray").ToArray();
        if (JustUpdated) Updater.CleanupOld();

        // Optional for macro pads:  MultiScreen.exe netflix | youtubetv | ... | layout | close
        if (args.Length > 0)
        {
            try
            {
                string a = args[0].ToLowerInvariant().TrimStart('-', '/');
                var screens = Screen.AllScreens.OrderBy(s => s.Bounds.Y).ThenBy(s => s.Bounds.X).ToList();
                if (a == "close") Launcher.CloseAll();
                else if (a.StartsWith("fav:"))
                {
                    string name = args[0].Substring(args[0].IndexOf(':') + 1);
                    var p = Presets.All.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (p == null) throw new Exception("No favorite named " + name);
                    var resolved = Presets.Resolve(p, screens);
                    var inFav = new HashSet<string>(resolved.Select(x => x.Item1.DeviceName));
                    foreach (var sc in screens) if (!inFav.Contains(sc.DeviceName) && Audio.IsLive(sc.DeviceName)) Launcher.CloseOn(sc);
                    foreach (var it in resolved)
                    {
                        var svc = Catalog.FromKey(it.Item2); if (svc == null) continue;
                        Launcher.OpenOn(it.Item1, svc, Settings.FullScreen);
                        Settings.Muted[it.Item1.DeviceName] = it.Item3; Settings.Save();
                    }
                    Audio.ApplyNow();
                }
                else if (a == "layout")
                {
                    foreach (var s in screens) { string k; if (Settings.Assign.TryGetValue(s.DeviceName, out k)) { var svc = Catalog.FromKey(k); if (svc != null) Launcher.OpenOn(s, svc, Settings.FullScreen); } }
                }
                else
                {
                    var svc = a.StartsWith("http") ? Catalog.Custom(args[0]) : Catalog.Find(a);
                    if (svc == null) throw new Exception("Unknown app: " + args[0]);
                    foreach (var s in screens) Launcher.OpenOn(s, svc, Settings.FullScreen);
                }
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "MultiScreen"); }
            return;
        }

        // only one panel at a time: opening it again brings the running one (maybe hiding in the tray) back
        try { ShowMsg = Native.RegisterWindowMessage("MultiScreen_ShowPanel_v1"); } catch { }
        bool firstInstance;
        single = new System.Threading.Mutex(true, "MultiScreen_SingleInstance_v1", out firstInstance);
        if (!firstInstance && JustUpdated)
        {
            try { firstInstance = single.WaitOne(15000); } catch (System.Threading.AbandonedMutexException) { firstInstance = true; }
        }
        if (!firstInstance)
        {
            if (ShowMsg != 0) Native.PostMessage(new IntPtr(0xFFFF), ShowMsg, IntPtr.Zero, IntPtr.Zero);
            return;
        }

        Helper.Write();
        Bridge.Start();
        Remote.Start();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
        GC.KeepAlive(single);
    }
}
