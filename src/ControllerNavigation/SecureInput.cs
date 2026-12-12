using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using SDL;
using static SDL.SDL3;

namespace ControllerNavigation;

/// <summary>
/// Controller input on the secure desktop (the UAC consent prompt, the lock and sign-in screens):
/// the one surface the ordinary input helper (ElevatedInput) cannot reach, because Windows switches
/// input to the Winlogon desktop and only a process at System integrity may inject there.
///
/// Two hops, both as LocalSystem, both refusing to run unless they are the installed exe in Program
/// Files (Elevation.Enter):
///   --secure-input-helper        the launcher. A scheduled task (AppTasks.SecureInput) runs it, so
///                                it starts in session 0 (service isolation). It duplicates its own
///                                SYSTEM token into the active console session and relaunches itself
///                                there on WinSta0\Winlogon.
///   --secure-input-helper child  the worker, now in the user's session on the Winlogon desktop. It
///                                reads physical pads with SDL (a fixed accessibility map, never the
///                                user's own; virtual pads are ignored so no unelevated program can
///                                drive a prompt) and, while the input desktop is the secure one,
///                                sends mouse and keys to it. It exits a few seconds after the secure
///                                desktop goes away, so it lives no longer than the prompt or lock.
///
/// The tray app starts the task through SecureDesktopWatch when it sees the secure desktop appear.
/// </summary>
static class SecureInput
{
    public static int Run(string[] args)
    {
        var child = args.Contains("child");
        try
        {
            return child ? Child() : Launcher();
        }
        catch (Exception e)
        {
            Log.Error(child ? "Secure input helper" : "Secure input launcher", e);
            return 1;
        }
        finally
        {
            Log.Flush();
        }
    }

    // --- Launcher: session 0, as SYSTEM -----------------------------------------------------

    static int Launcher()
    {
        if (!Elevation.Enter("Secure input launcher", "secure-input.log") || !IsSystem())
            return 1;
        var session = WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF)
        {
            Log.Info("Secure input launcher: no active console session; nothing to do");
            return 0;
        }
        Log.Info($"Secure input launcher: hopping into session {session}");

        IntPtr token = IntPtr.Zero,
            duplicate = IntPtr.Zero;
        var pinned = default(GCHandle);
        try
        {
            if (
                !OpenProcessToken(
                    GetCurrentProcess(),
                    TOKEN_DUPLICATE
                        | TOKEN_ASSIGN_PRIMARY
                        | TOKEN_QUERY
                        | TOKEN_ADJUST_DEFAULT
                        | TOKEN_ADJUST_SESSIONID,
                    out token
                )
            )
                return Fail("OpenProcessToken");
            if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, IntPtr.Zero, 2, 1, out duplicate)) // SecurityImpersonation, TokenPrimary
                return Fail("DuplicateTokenEx");
            if (
                !SetTokenInformation(
                    duplicate,
                    12 /* TokenSessionId */
                    ,
                    ref session,
                    sizeof(uint)
                )
            )
                return Fail("SetTokenInformation(TokenSessionId)");

            // The worker gets an explicit, clean environment so its own Elevation.Enter still sees a
            // safe .NET unpack dir: ours was scrubbed of DOTNET_* when we entered, so inheritance
            // alone would no longer point .NET at the admin-only bundle folder.
            var block = EnvironmentBlock(out pinned);
            var info = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"WinSta0\Winlogon",
            };
            var exe = AppInfo.InstalledExe;
            var ok = CreateProcessAsUser(
                duplicate,
                exe,
                $"\"{exe}\" --secure-input-helper child",
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW,
                block,
                AppInfo.InstallDir,
                ref info,
                out var process
            );
            if (!ok)
                return Fail("CreateProcessAsUser");
            Log.Info($"Secure input launcher: worker started (pid {process.dwProcessId})");
            WaitForSingleObject(process.hProcess, INFINITE);
            CloseHandle(process.hThread);
            CloseHandle(process.hProcess);
        }
        finally
        {
            if (pinned.IsAllocated)
                pinned.Free();
            if (duplicate != IntPtr.Zero)
                CloseHandle(duplicate);
            if (token != IntPtr.Zero)
                CloseHandle(token);
        }
        Log.Info("Secure input launcher: done");
        return 0;
    }

    static int Fail(string what)
    {
        Log.Error($"Secure input launcher: {what} failed (error {Marshal.GetLastWin32Error()})");
        return 1;
    }

    // Our current (already cleaned) environment, plus the admin-only bundle dir so the worker's
    // StartedClean check passes. Sorted case-insensitively, the double-null-terminated form Windows wants.
    static IntPtr EnvironmentBlock(out GCHandle pinned)
    {
        var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            vars[(string)e.Key] = e.Value as string ?? "";
        vars["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Elevation.BundleDir;
        vars.Remove("DOTNET_STARTUP_HOOKS");
        var text = new StringBuilder();
        foreach (var (name, value) in vars)
            text.Append(name).Append('=').Append(value).Append('\0');
        text.Append('\0');
        var bytes = Encoding.Unicode.GetBytes(text.ToString());
        pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        return pinned.AddrOfPinnedObject();
    }

    // --- Worker: the console session, on the Winlogon desktop -------------------------------

    /// <summary>The secure desktop must have been gone this long before the worker exits.</summary>
    const int LingerMs = 5000;

    static int Child()
    {
        if (!Elevation.Enter("Secure input helper", "secure-input-child.log") || !IsSystem())
            return 1;
        var cell = new PadStateCell();
        var stop = new CancellationTokenSource();
        var reader = new Thread(() => ReadPads(cell, stop.Token))
        {
            IsBackground = true,
            Name = "SecureInput pads",
        };
        reader.Start();
        try
        {
            Drive(cell);
        }
        finally
        {
            stop.Cancel();
            reader.Join(1000);
        }
        return 0;
    }

    // Follow the input desktop; while it is the secure one, apply the fixed map to it.
    static void Drive(PadStateCell cell)
    {
        IntPtr held = IntPtr.Zero;
        string? heldName = null;
        var map = new FixedMap();
        var lastSecure = Environment.TickCount64;
        var accX = 0.0;
        var accY = 0.0;
        while (Environment.TickCount64 - lastSecure < LingerMs)
        {
            var input = OpenInputDesktop(0, false, DESKTOP_ALL);
            var name = input == IntPtr.Zero ? null : DesktopName(input);
            var secure = name == "Winlogon";
            if (secure)
            {
                lastSecure = Environment.TickCount64;
                if (name != heldName)
                {
                    // SetThreadDesktop binds SendInput's target; this thread owns no window, so it holds.
                    if (SetThreadDesktop(input))
                    {
                        if (held != IntPtr.Zero)
                            CloseDesktop(held);
                        held = input;
                        heldName = name;
                        input = IntPtr.Zero;
                    }
                    else
                        Log.Warn(
                            $"Secure input helper: SetThreadDesktop(Winlogon) failed (error {Marshal.GetLastWin32Error()})"
                        );
                }
                if (heldName == "Winlogon")
                    map.Apply(cell.Value, ref accX, ref accY);
            }
            else if (heldName is not null)
                map.Release(); // left the secure desktop: drop anything held so it never sticks
            if (input != IntPtr.Zero)
                CloseDesktop(input);
            Thread.Sleep(8);
        }
        map.Release();
        if (held != IntPtr.Zero)
            CloseDesktop(held);
        Log.Info("Secure input helper: secure desktop gone; exiting");
    }

    static bool IsSystem()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true)
            return true;
        Log.Warn("Secure input: not running as LocalSystem; refused");
        return false;
    }

    // --- The fixed accessibility map --------------------------------------------------------

    /// <summary>
    /// Stick moves the pointer, A clicks, B is Escape, the d-pad is the arrow keys, Y is Enter, X is
    /// Backspace, Start is Tab. Deliberately not the user's own map: only enough to answer a prompt
    /// or move around the lock screen, and nothing a saved mapping could redirect.
    /// </summary>
    sealed class FixedMap
    {
        const double Deadzone = 0.20;
        const double MaxStep = 18; // pixels per frame at full tilt (~125 Hz)
        uint last;
        bool leftDown;
        readonly long[] nextRepeat = new long[4]; // up, down, left, right

        static readonly ushort[] ArrowVk = [0x26, 0x28, 0x25, 0x27];
        static readonly uint[] ArrowBit =
        [
            (uint)PadBit.Up,
            (uint)PadBit.Down,
            (uint)PadBit.Left,
            (uint)PadBit.Right,
        ];

        public void Apply(PadState s, ref double accX, ref double accY)
        {
            Point(s.LX, s.LY, ref accX, ref accY);

            var a = (s.Buttons & (uint)PadBit.A) != 0;
            if (a != leftDown)
            {
                Input.MouseButton(Input.Button.Left, a);
                leftDown = a;
            }

            var now = Environment.TickCount64;
            for (var i = 0; i < ArrowVk.Length; i++)
            {
                var down = (s.Buttons & ArrowBit[i]) != 0;
                var was = (last & ArrowBit[i]) != 0;
                if (down && (!was || now >= nextRepeat[i]))
                {
                    Input.Tap(ArrowVk[i]);
                    nextRepeat[i] = now + (was ? 120 : 400);
                }
            }

            Edge(s.Buttons, (uint)PadBit.B, 0x1B); // Escape
            Edge(s.Buttons, (uint)PadBit.Y, 0x0D); // Enter
            Edge(s.Buttons, (uint)PadBit.X, 0x08); // Backspace
            Edge(s.Buttons, (uint)PadBit.Start, 0x09); // Tab
            last = s.Buttons;
        }

        void Edge(uint buttons, uint bit, ushort vk)
        {
            if ((buttons & bit) != 0 && (last & bit) == 0)
                Input.Tap(vk);
        }

        void Point(short lx, short ly, ref double accX, ref double accY)
        {
            double nx = lx / 32767.0,
                ny = ly / 32767.0;
            var mag = Math.Sqrt(nx * nx + ny * ny);
            if (mag <= Deadzone)
                return;
            var t = Math.Min(1.0, (mag - Deadzone) / (1 - Deadzone));
            var step = t * t * MaxStep / mag;
            accX += nx * step;
            accY += ny * step;
            int dx = (int)accX,
                dy = (int)accY;
            accX -= dx;
            accY -= dy;
            Input.MoveBy(dx, dy);
        }

        /// <summary>Let go of anything held, so a button down when the prompt closed never sticks.</summary>
        public void Release()
        {
            if (leftDown)
            {
                Input.MouseButton(Input.Button.Left, false);
                leftDown = false;
            }
            last = 0;
            Array.Clear(nextRepeat);
        }
    }

    enum PadBit : uint
    {
        A = 1,
        B = 2,
        X = 4,
        Y = 8,
        Up = 16,
        Down = 32,
        Left = 64,
        Right = 128,
        Start = 256,
    }

    readonly record struct PadState(short LX, short LY, uint Buttons);

    /// <summary>Holds the latest pad state as an immutable box, swapped whole so Drive never reads a torn struct.</summary>
    sealed class PadStateCell
    {
        volatile StrongBox<PadState> box = new(default);

        public PadState Value => box.Value;

        public void Set(PadState state) => box = new StrongBox<PadState>(state);
    }

    // --- SDL pad reading (its own thread, the only one that touches SDL) --------------------

    static unsafe void ReadPads(PadStateCell cell, CancellationToken stop)
    {
        // The same hints PadReader uses: never change a pad's state (LEDs), take events in the
        // background with no focus, keep SDL's raw-input window off this thread.
        SDL_SetHint(SDL_HINT_JOYSTICK_ENHANCED_REPORTS, "0");
        SDL_SetHint(SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS, "1");
        SDL_SetHint(SDL_HINT_JOYSTICK_THREAD, "1");
        SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI_PS4, "1");
        SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI_PS5, "1");
        SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI_SWITCH, "1");
        SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI_JOY_CONS, "1");
        SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI_PS5_PLAYER_LED, "0");
        SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI_SWITCH_PLAYER_LED, "0");
        SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI_XBOX_360_PLAYER_LED, "0");
        if (!SDL_Init(SDL_InitFlags.SDL_INIT_GAMEPAD))
        {
            Log.Error($"Secure input helper: SDL did not start: {SDL_GetError()}");
            return;
        }
        SDL_SetGamepadEventsEnabled(false);
        SDL_SetJoystickEventsEnabled(false);

        var open = new List<nint>();
        var openIds = new HashSet<SDL_JoystickID>();
        var nextScan = 0L;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var now = Environment.TickCount64;
                if (now >= nextScan)
                {
                    Rescan(open, openIds);
                    nextScan = now + 1000;
                }
                SDL_UpdateGamepads();
                cell.Set(Merge(open));
                Thread.Sleep(5);
            }
        }
        finally
        {
            foreach (var g in open)
                SDL_CloseGamepad((SDL_Gamepad*)g);
            SDL_Quit();
        }
    }

    // Reopen pads only when the set of eligible controllers changes, so a prompt left up for a while
    // is not a stream of close/reopen (a dropped frame each time) and one log line per pad per second.
    static unsafe void Rescan(List<nint> open, HashSet<SDL_JoystickID> openIds)
    {
        SDL_UpdateGamepads();
        using var ids = SDL_GetJoysticks();
        var eligible = new HashSet<SDL_JoystickID>();
        if (ids is not null)
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                if ((bool)SDL_IsGamepad(id) && !IsVirtual(id))
                    eligible.Add(id);
            }
        if (eligible.SetEquals(openIds))
            return;
        foreach (var g in open)
            SDL_CloseGamepad((SDL_Gamepad*)g);
        open.Clear();
        openIds.Clear();
        foreach (var id in eligible)
        {
            var g = SDL_OpenGamepad(id);
            if (g != null)
            {
                open.Add((nint)g);
                openIds.Add(id);
                Log.Info(
                    $"Secure input helper: reading {SDL_GetGamepadNameForID(id) ?? "controller"}"
                );
            }
        }
    }

    static bool IsVirtual(SDL_JoystickID id) =>
        (SDL_GetJoystickVendorForID(id) == 0x28DE && SDL_GetJoystickProductForID(id) == 0x11FF) // Steam Input
        || DeviceTree.IsVirtual(SDL_GetJoystickPathForID(id));

    static unsafe PadState Merge(List<nint> open)
    {
        uint buttons = 0;
        short lx = 0,
            ly = 0;
        foreach (var handle in open)
        {
            var g = (SDL_Gamepad*)handle;
            if (SDL_GetGamepadButton(g, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_SOUTH))
                buttons |= (uint)PadBit.A;
            if (SDL_GetGamepadButton(g, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_EAST))
                buttons |= (uint)PadBit.B;
            if (SDL_GetGamepadButton(g, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_WEST))
                buttons |= (uint)PadBit.X;
            if (SDL_GetGamepadButton(g, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_NORTH))
                buttons |= (uint)PadBit.Y;
            if (SDL_GetGamepadButton(g, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_UP))
                buttons |= (uint)PadBit.Up;
            if (SDL_GetGamepadButton(g, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_DOWN))
                buttons |= (uint)PadBit.Down;
            if (SDL_GetGamepadButton(g, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_LEFT))
                buttons |= (uint)PadBit.Left;
            if (SDL_GetGamepadButton(g, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_RIGHT))
                buttons |= (uint)PadBit.Right;
            if (SDL_GetGamepadButton(g, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_START))
                buttons |= (uint)PadBit.Start;
            var x = SDL_GetGamepadAxis(g, SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTX);
            var y = SDL_GetGamepadAxis(g, SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTY);
            if (Math.Abs(x) > Math.Abs(lx))
                lx = x;
            if (Math.Abs(y) > Math.Abs(ly))
                ly = y;
        }
        return new PadState(lx, ly, buttons);
    }

    // --- Desktop and process P/Invoke -------------------------------------------------------

    const uint TOKEN_ASSIGN_PRIMARY = 0x0001,
        TOKEN_DUPLICATE = 0x0002,
        TOKEN_QUERY = 0x0008,
        TOKEN_ADJUST_DEFAULT = 0x0080,
        TOKEN_ADJUST_SESSIONID = 0x0100,
        MAXIMUM_ALLOWED = 0x02000000;
    const uint CREATE_UNICODE_ENVIRONMENT = 0x0400,
        CREATE_NO_WINDOW = 0x0800_0000,
        INFINITE = 0xFFFFFFFF;
    const uint DESKTOP_ALL = 0x000F_01FF;
    const int UOI_NAME = 2;

    internal static string DesktopName(IntPtr desktop)
    {
        var buffer = new byte[256];
        return GetUserObjectInformation(
            desktop,
            UOI_NAME,
            buffer,
            (uint)buffer.Length,
            out var need
        )
            ? Encoding.Unicode.GetString(buffer, 0, (int)Math.Max(0, need - 2))
            : "";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved,
            lpDesktop,
            lpTitle;
        public int dwX,
            dwY,
            dwXSize,
            dwYSize,
            dwXCountChars,
            dwYCountChars,
            dwFillAttribute,
            dwFlags;
        public short wShowWindow,
            cbReserved2;
        public IntPtr lpReserved2,
            hStdInput,
            hStdOutput,
            hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess,
            hThread;
        public int dwProcessId,
            dwThreadId;
    }

    [DllImport("kernel32.dll")]
    static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(
        IntPtr token,
        uint access,
        IntPtr attributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr duplicate
    );

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetTokenInformation(
        IntPtr token,
        int infoClass,
        ref uint value,
        uint length
    );

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessAsUser(
        IntPtr token,
        string? applicationName,
        string? commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        bool inheritHandles,
        uint flags,
        IntPtr environment,
        string? currentDirectory,
        ref STARTUPINFO startupInfo,
        out PROCESS_INFORMATION processInformation
    );

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(
        IntPtr handle,
        int index,
        byte[] info,
        uint length,
        out uint lengthNeeded
    );
}

/// <summary>
/// Watches for the secure desktop (UAC prompt, lock or sign-in screen) and starts the
/// AppTasks.SecureInput task when it appears, so the SYSTEM worker is up while it is shown. The
/// worker drops itself a few seconds after it goes away. Runs in the user's session, off a thread of
/// its own, so a locked session (where the input thread is quiet) is still covered.
/// </summary>
sealed class SecureDesktopWatch : IDisposable
{
    readonly Func<bool> hasPad;
    readonly Thread thread;
    volatile bool stopping;
    bool wasSecure;
    long nextStart;

    public SecureDesktopWatch(Func<bool> hasPad)
    {
        this.hasPad = hasPad;
        thread = new Thread(Run) { IsBackground = true, Name = "Secure desktop watch" };
    }

    public void Start() => thread.Start();

    public void Dispose()
    {
        stopping = true;
        if (thread.IsAlive)
            thread.Join(1000);
    }

    void Run()
    {
        while (!stopping)
        {
            try
            {
                var secure = IsSecureNow();
                if (secure && !wasSecure)
                    Log.Info("Secure desktop shown");
                wasSecure = secure;
                if (secure && hasPad() && Environment.TickCount64 >= nextStart)
                {
                    nextStart = Environment.TickCount64 + 3000;
                    Kick();
                }
            }
            catch (Exception e)
            {
                Log.Warn($"Secure desktop watch: {e.Message}");
            }
            Thread.Sleep(400);
        }
    }

    bool failed;

    void Kick()
    {
        try
        {
            AppTasks.Run(AppTasks.SecureInput);
        }
        catch (Exception e)
        {
            if (!failed)
            {
                failed = true;
                Log.Warn(
                    $"Secure desktop watch: could not start the \\ControllerNavigation\\SecureInput task ({e.Message}); run the installer again"
                );
            }
        }
    }

    // The input desktop is the secure one when its name is not "Default": the lock and sign-in
    // screens and the UAC prompt all live on Winlogon. A denied open (no handle) means the same: a
    // standard-rights process cannot open the secure desktop.
    static bool IsSecureNow()
    {
        var desktop = SecureInput.OpenInputDesktop(
            0,
            false,
            0x0001 /* DESKTOP_READOBJECTS */
        );
        if (desktop == IntPtr.Zero)
            return true;
        try
        {
            // Anything but "Default" is treated as secure, including a name we could not read: a
            // false positive only starts a worker that finds no Winlogon desktop and exits; a false
            // negative would leave the controller dead on the prompt.
            return SecureInput.DesktopName(desktop) != "Default";
        }
        finally
        {
            SecureInput.CloseDesktop(desktop);
        }
    }
}
