# ConnectionMgr — Copilot Instructions

Network connection monitoring/blocking tool for Windows: .NET 9 WPF (x64) desktop app by wolfSYS.net. Shows all active TCP/UDP connections (IPv4/IPv6), blocks them via Windows Firewall rules or hosts-file entries, and offers AI analysis through any OpenAI-compatible API (OpenAI, Ollama, LM Studio).

## Build & Run

```powershell
# Build (root solution is the canonical one; ConnectionMgr\ConnectionMgr.sln is a legacy duplicate)
dotnet build Tools.ConnectionMgr.sln

# Run (requires admin — app.manifest sets requireAdministrator)
dotnet run --project ConnectionMgr\ConnectionMgr.csproj

# Release publish (output feeds the Inno Setup installer)
dotnet publish ConnectionMgr\ConnectionMgr.csproj -c Release
```

- Target framework: `net9.0-windows10.0.20348.0`, WPF, x64 only.
- **No test project and no linter config exist.** Validate changes by building and manually running the app.
- The app manipulates the Windows Firewall, hosts file, and can kill processes — it must run elevated.

## Release Process (version bumps must stay in sync)

When releasing a new version, update **all** of:
1. `ConnectionMgr\ConnectionMgr.csproj` — `FileVersion` and `AssemblyVersion` (currently 4-part, e.g. `1.0.1.17`)
2. `InnoSetup\SetupConnectionsMgr.iss` — `MyAppVersion` define
3. `update.xml` (root) and `AutoUpdaterNET\update.xml` — version + changelog URL (AutoUpdater.NET feed hosted at downloads.wolfsys.net)
4. `changelog.html` / `AutoUpdaterNET\changelog.html`

Installer is built with Inno Setup from `InnoSetup\SetupConnectionsMgr.iss`, which packages `ConnectionMgr\bin\Release\publish\` (note: the .iss hardcodes absolute `W:\WOLFSYS\...` paths).

## Architecture

- **DI / Host**: `App.xaml.cs` builds a `Microsoft.Extensions.Hosting` host and registers everything as singletons (pages, view models, services). `ApplicationHostService` (hosted service) opens `MainWindow` and navigates to `ConnectionsPage`. All DI registration lives in `App.xaml.cs` — new pages/services must be registered there.
- **MVVM**: CommunityToolkit.Mvvm (`[ObservableProperty]`, `[RelayCommand]`). `Usings.cs` provides global usings for `System`, `System.Windows`, and the toolkit MVVM namespaces — don't re-import them per file.
- **Connection data flow**: `Helpers\ConnectionCollector` (static) enumerates connections via P/Invoke (`NativeMethods.GetExtendedTcpTable`/`GetExtendedUdpTable`, IPv4 + IPv6, gated by `Settings.Default.Capture*` flags). `Services\BackgroundConnectionService` (hosted service) polls it every 15 seconds and streams items via `OnConnectionAdded`/`OnCollectionCompleted`; host names are resolved separately in the background via `OnHostNameResolved` (never blocking the poll loop); `ConnectionsViewModel` subscribes and applies diff-based updates.
- **Firewall blocking**: rules are created through `WindowsFirewallHelper` and always suffixed with `#ConnectionMgr`. The Firewall page only shows rules whose name contains that tag (see `StripAppTagFromFwRuleConverter`) — keep the tag convention when touching firewall code.
- **Settings**: `Properties.Settings` (`Settings.Default`) is used directly throughout the codebase (not injected). Because WPF resets settings when the assembly version changes, `Helpers\SettingsUpgradeManager.EnsureUpgraded()` migrates old values on version bump — don't remove or bypass it.
- **AI**: `Helpers\OpenAiChatService` wraps the `OpenAI` SDK pointed at a configurable endpoint (any OpenAI-compatible server). Credentials/model come from settings.
- **Logging**: Serilog via `Interfaces\ILoggerService` / `Services\LoggerService`; logs land in `%LocalAppData%\wolfSYS\Tools\ConnectionMgr\logfiles\log.txt`.

## Conventions

- Folder layout: `Views\{Windows,Pages,Dialogs}`, `ViewModels\{Windows,Pages,Dialogs}`, `Services`, `Helpers`, `Models`, `Converters`, `ExtensionMethods`, `Interfaces`.
- Indentation is tabs in most source files; nullable reference types and implicit usings are enabled.
- UI is WPF-UI (`WPF-UI` package): `NavigationView`-based shell, `SymbolIcon`/`SymbolRegular` icons, `SnackbarService` for notifications, `ContentDialogService` for dialogs. Follow existing page/dialog patterns when adding UI.
- New nav entries go in `MainWindowViewModel` (`_menuItems` / `_footerMenuItems`).
- Native/Win32 interop lives in `Helpers\NativeMethods.cs`.
