# AzerothCore WotLK Launcher

A portable Windows launcher for named World of Warcraft clients. Double-click a saved entry or select it and click Launch. You can launch multiple instances of the same client.

The launcher stores its list in `clients.json` beside the executable. Paths on the same drive are saved relative to the launcher when possible. Keep the same relative folder layout when moving the launcher and clients, or edit their paths afterward.

## Build

On Windows with .NET Framework 4.x, run this from PowerShell in the repository:

```powershell
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /target:winexe /optimize+ /win32icon:Launcher.ico '/out:WoW Launcher.exe' /reference:System.Windows.Forms.dll,System.Drawing.dll,System.Web.Extensions.dll Launcher.cs
```

To embed artwork you have permission to use, add `/resource:Northrend.png,Northrend.png` to the compiler arguments. The launcher also runs without an image.

## Local files and trust

Keep `clients.json` private if it contains personal paths. The launcher does not store logins. It checks TCP reachability of the login address in each client's realmlist.wtf when it opens and every 30 seconds. It respects explicit ports and defaults to 3724. Online means the login port accepted a connection. It does not confirm that character login or gameplay is available. It launches the selected executable directly in its own folder. Only use trusted executables and keep the launcher folder writable only by people you trust.
