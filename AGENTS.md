# Controller Navigation

A .NET 10 WinForms tray app: any controller (SDL3) drives the desktop as a mouse and keyboard, except in games and apps that read the controller themselves (detected). Design and decisions: `docs/SPEC.md`. The code wins where they differ, then update the spec. The repository is public.

## Verify

```bash
dotnet build src/ControllerNavigation
dotnet run -c Release --project tests/ControllerNavigation.Tests
```

- The tests are a console harness (`Harness.cs`): it runs every static class named `*Tests` with a `public static void Run()`. `-- -v` lists each check, `-- <word>` runs only the groups with that word in their name.
- Several builds at once in one checkout: set `CN_BUILD_DIR` to a folder of your own first, so `bin` and `obj` go there.
- Release: set the version in `Directory.Build.props`, then push the tag `v<version>`. Installed copies update themselves to whatever is published, unsigned.

## Rules

- **Never let the app change a controller's state** (SDL hints in `PadReader.StartSdl`, `Pads.cs`): games read the same pad. Only the input thread calls SDL.
- **Anything elevated** (installer, update job, input helper, secure desktop helper) must refuse to run unless it is the exe in Program Files: a user could replace an exe anywhere else and gain administrator rights.
- **The secure desktop helper** (`SecureInput.cs`: UAC prompt, lock screen) runs as SYSTEM. It uses a fixed button map, never the user's own, ignores virtual pads and takes no input from a user process, or a program could approve its own elevation.
- The settings window is plain native WinForms, not a web page: the owner's choice. Only the on-screen keyboard is one (WebView2, from HTPC).
- The controller menu (Start + R3) never takes the focus: the engine hands it every press while it is open.
- Much of the code comes from the HTPC launcher (`..\HTPC\launcher\src\Launcher`): look there before writing input, elevation or update code. The two apps stay independent copies.

## Where to look

- `Engine.cs`: the mapping rules (who owns a press, layers, long press, repeat) and the pointer thread, tested with a fake `IOutput`.
- `Foreground.cs`: which app is in front and its rules. `GameDetector.cs`: whether an app without a rule is a game.
- `ElevatedInput.cs`, `InputHelper.cs`, `InputFrame.cs`: input to administrator windows. `Installer.cs`, `Updater.cs`: installing and the scheduled tasks.
- `TrayApp.cs` wires everything. `Contracts.cs` holds the shared types.
