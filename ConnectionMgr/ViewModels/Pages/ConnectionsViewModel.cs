using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using ConnectionMgr.ExtensionMethods;
using ConnectionMgr.Helpers;
using ConnectionMgr.Models;
using ConnectionMgr.Properties;
using ConnectionMgr.Services;
using ConnectionMgr.Views.Dialogs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualBasic;
using Serilog.Core;
using WindowsFirewallHelper;
using Wpf.Ui;

namespace ConnectionMgr.ViewModels.Pages
{
	/// <summary>
	/// Provides the ViewModel logic for the <see cref="ConnectionMgr.Views.Pages.ConnectionsPage"> view.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This ViewModel derives from <see cref="PagesBaseViewModel"/> and uses
	/// <see cref="CommunityToolkit.Mvvm.ComponentModel.ObservableObject"/> to raise
	/// <see cref="INotifyPropertyChanged.PropertyChanged"/> automatically.
	/// </para><para>
	/// The class is marked <c>partial</c> so that the CommunityToolkit.Mvvm
	/// source generators can add the backing fields for <see cref="[ObservableProperty]"/> attributes.
	/// </para>
	/// </remarks>
	public partial class ConnectionsViewModel : PagesBaseViewModel
	{
		private readonly BackgroundConnectionService _backgroundService;


		//[ObservableProperty]
		//public ObservableCollection<NetworkConnectionInfo> _connections = new();

		private ObservableCollection<NetworkConnectionInfo> _connections = new ObservableCollection<NetworkConnectionInfo>();
		public ObservableCollection<NetworkConnectionInfo> Connections => _connections;


		[ObservableProperty]
		private NetworkConnectionInfo _currentSelection;

		private bool _isInitialized = false;

		public ConnectionsViewModel(
					Interfaces.ILoggerService logger,
					IContentDialogService dialogService,
					ISnackbarService snackbarService,
					BackgroundConnectionService backgroundService)
					: base(logger, dialogService, snackbarService)
		{
			// BaseVM will care about most DY except background connections collector service
			_backgroundService = backgroundService;
		}

		private async void LoadInitialData()
		{
			_logger.Debug("ConnectionsVM::LoadInitialData");

			// Get initial data from service
			var initialData = _backgroundService.GetCurrentConnections();
			ApplyConnections(initialData);

			// The list is populated immediately – hide the progress ring.
			await SetProgressAsync(false);
		}

		public override Task OnNavigatedFromAsync()
		{
			_logger.Debug("ConnectionsVM::OnNavigatedFromAsync - unsubscribing");
			CurrentSelection = null;
			Connections.Clear();

			// Unsubscribe to prevent memory leaks. The background service is owned by the
			// host and keeps running – it must not be stopped/started from the page.
			_backgroundService.OnConnectionAdded -= BackgroundService_OnConnectionAdded;
			_backgroundService.OnCollectionCompleted -= BackgroundService_OnCollectionCompleted;
			_backgroundService.OnHostNameResolved -= BackgroundService_OnHostNameResolved;
			_isInitialized = false;

			return Task.CompletedTask;
		}

		public override Task OnNavigatedToAsync()
		{
			_logger.Debug("ConnectionsVM::OnNavigatedToAsync");
			if (!_isInitialized)
			{
				LoadInitialData();

				// Subscribe to events of background service
				_backgroundService.OnConnectionAdded += BackgroundService_OnConnectionAdded;
				_backgroundService.OnCollectionCompleted += BackgroundService_OnCollectionCompleted;
				_backgroundService.OnHostNameResolved += BackgroundService_OnHostNameResolved;

				_isInitialized = true;
			}
			return Task.CompletedTask;
		}

		private void BackgroundService_OnConnectionAdded(object sender, NetworkConnectionInfo conn)
		{
			// run it on the UI thread
			try
			{
				Application.Current.Dispatcher.BeginInvoke(() =>
				{
					// Add-only: the list grows item by item while streaming. Removal of
					// vanished items happens in OnCollectionCompleted (full diff).
					if (!_connections.Any(c => ConnectionKey(c) == ConnectionKey(conn)))
						_connections.Add(conn);
				});
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "ConnectionsVM::BackgroundService_OnConnectionAdded");
				ShowError(ex);
			}
		}

		private void BackgroundService_OnCollectionCompleted(object sender, List<NetworkConnectionInfo> finalConnections)
		{
			// run it on the UI thread
			try
			{
				Application.Current.Dispatcher.BeginInvoke(() =>
				{
					// Remove items that are no longer part of the latest batch.
					ApplyConnections(finalConnections);
				});
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "ConnectionsVM::BackgroundService_OnCollectionCompleted");
				ShowError(ex);
			}
		}

		private void BackgroundService_OnHostNameResolved(object sender, (NetworkConnectionInfo Connection, string HostName) e)
		{
			// The event is raised on a background thread – dispatch to the UI thread.
			try
			{
				_logger.Debug($"OnHostNameResolved event fired: {e.Connection.RemoteAddress} → {e.HostName}");
				Application.Current.Dispatcher.BeginInvoke(() =>
				{
					// The collector creates new objects on every poll, so the resolved
					// object is usually NOT the one displayed in the list. Match by
					// connection key instead of reference equality and update the item
					// that is actually shown.
					var key = ConnectionKey(e.Connection);
					var existing = _connections.FirstOrDefault(c => ConnectionKey(c) == key);
					_logger.Debug($"OnHostNameResolved dispatch: key={key}, listCount={_connections.Count}, match={(existing != null ? "FOUND" : "NOT FOUND")}");
					if (existing != null)
						existing.RemoteHostName = e.HostName;   // Setter -> PropertyChanged -> UI
				});
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "ConnectionsVM::BackgroundService_OnHostNameResolved");
				ShowError(ex);
			}
		}

		/// <summary>
		/// Identity key of a connection – the collector creates new objects on every poll,
		/// so reference equality cannot be used.
		/// </summary>
		private static string ConnectionKey(NetworkConnectionInfo c)
			=> $"{c.Protocol}|{c.LocalAddress}|{c.LocalPort}|{c.RemoteAddress}|{c.RemotePort}";

		/// <summary>
		/// Diff-based incremental update: adds new items, removes vanished ones and keeps
		/// existing items untouched (no flickering, resolved host names are preserved).
		/// Must be called on the UI thread.
		/// </summary>
		private void ApplyConnections(IReadOnlyList<NetworkConnectionInfo> newConnections)
		{
			var newKeys = new HashSet<string>(newConnections.Select(ConnectionKey));
			var existingKeys = new HashSet<string>(_connections.Select(ConnectionKey));

			for (int i = _connections.Count - 1; i >= 0; i--)
			{
				if (!newKeys.Contains(ConnectionKey(_connections[i])))
					_connections.RemoveAt(i);
			}

			foreach (var conn in newConnections)
			{
				if (!existingKeys.Contains(ConnectionKey(conn)))
				{
					_connections.Add(conn);
				}
				else
				{
					// The connection is already displayed (older object). Carry over an
					// already-resolved host name so the new batch object stays consistent.
					var existingItem = _connections.FirstOrDefault(c => ConnectionKey(c) == ConnectionKey(conn));
					if (existingItem != null && existingItem.HasResolvedHostName)
						conn.RemoteHostName = existingItem.RemoteHostName;
				}
			}
		}

		[RelayCommand(CanExecute = nameof(CanBlockViaHostFile))]
		private async Task BlockViaHostFile(NetworkConnectionInfo info)
		{
			// local function since we only need it for BlockViaHostFile()
			bool DoesEntryExist(NetworkConnectionInfo info, string[] hostFileEntries)
			{
				if (hostFileEntries.Length == 0)
					return false;
				else
				{
					// RemoteHostName is pre-resolved by the background service – never call
					// GetHostName() here (it would block the UI thread on a DNS lookup).
					var na = info.RemoteHostName;
					foreach (var entry in hostFileEntries)
					{
						if (string.IsNullOrEmpty(entry.Trim()))
							continue;
						if (entry.Contains(na) && !entry.Trim().StartsWith("#"))
							return true;
					}
					return false;
				}
			}

			try
			{
				string[] hostFileEntries = File.ReadAllLines(@"C:\Windows\System32\drivers\etc\hosts");

				if (DoesEntryExist(info, hostFileEntries))
				{
					// we already have an entry in hosts file for the given host name
					var msg = $"An entry for the host name {info.RemoteHostName} already exists in the Windows Hosts file, aborting.";
					_logger.Debug(msg);
					ShowWarning("Failed.", msg);
				}
				else
				{
					// add remote host name to hosts file and let it point to localhost
					string hostName = info.RemoteHostName;
					string[] actions = new string[4];
					actions[0] = "#";
					actions[1] = $"# BLOCK connection to host name [{hostName}]      #ConnectionMgr";

					if (info.RemoteAddress?.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
						actions[2] = $"::1	{hostName}";
					else
						actions[2] = $"127.0.0.1	{hostName}";

					File.AppendAllLines(@"C:\Windows\System32\drivers\etc\hosts", actions);

					_logger.Information(actions[1].Replace("#ConnectionMgr", "(Windows Hosts file)"));
					ShowInfo("Done", $"The host name {hostName} has been blocked via the Windows Hosts file.");
				}
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "ConnectionsVM::BlockViaHostFile");
				ShowError(ex);
			}
		}

		private bool CanBlockViaHostFile(NetworkConnectionInfo info)
		{
			if (info != null)
			{
				// RemoteHostName is pre-resolved by the background service (falls back to
				// the IP address) – never call GetHostName() here (blocking DNS on UI thread).
				var na = info.RemoteHostName;
				if (!string.IsNullOrEmpty(na) &&
					na != info.RemoteAddress?.ToString() &&
					na != "::1" &&
					na != "127.0.0.1")
						return true;
			}

			return false;
		}

		private bool CanFirewallBlockProcess(NetworkConnectionInfo info)
		{
			if (info != null)
			{
				// FW can only block processes with a given binary executeable
				if (!info.NormalizedProcessPath.StartsWith("PID:"))
					return true;
				else
					return false;
			}
			else
				return false;
		}

		private bool CanKillProcess(NetworkConnectionInfo info)
		{
			if (info != null)
			{
				if (!info.NormalizedProcessPath.StartsWith("PID:"))
					return true;
				else
				{
					// 0|4 => false, every other PID => true
					return Regex.IsMatch(info.NormalizedProcessPath, @"^PID:(?![04]$)\d+$");
				}
			}
			else
				return false;
		}

		private bool CanShowDetails(NetworkConnectionInfo info)
		{
			return info != null ? true : false;
		}

		private bool CanShowFirewall(NetworkConnectionInfo info)
		{
			return info != null ? true : false;
		}

		[RelayCommand(CanExecute = nameof(CanShowFirewall))]
		private async Task FirewallBlockPort(NetworkConnectionInfo info)
		{
			try
			{
				if (await FirewallConfirmWarning())
				{
					var portNr = info.LocalPort;
					var ruleName = await ShowInputDialog("Rule Name",
						"Enter a unique name for the new rule that should be added to Windows Firewall.",
						$"BLOCK LOCAL PORT {portNr}");

					if (!string.IsNullOrEmpty(ruleName))
					{
						if (!ruleName.Contains("#ConnectionMgr"))
							ruleName += " #ConnectionMgr";

						if (!FirewallRuleAlreadyExists(ruleName))
						{
							var rule = FirewallManager.Instance.CreatePortRule(
								ruleName,
								FirewallAction.Block,
								(ushort)portNr,
								FirewallProtocol.Any
							);
							FirewallManager.Instance.Rules.Add(rule);

							_logger.Information($"Added rule '{ruleName}' for local port '{portNr}' to the Windows Firewall.");
							ShowInfo("Sucess", $"New rule for blocking local port {portNr} added to Windows Firewall.");
						}
						else
						{
							_logger.Warning($"A Firewall rule with the name '{ruleName}' already exists, aborting.");
							ShowWarning("Rule already exists", "A Rule with this name already exists in your Windows Firewall configuration.");
						}
					}
				}
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "ConnectionVM::FirewallBlockPort");
				ShowError(ex);
			}
		}

		[RelayCommand(CanExecute = nameof(CanFirewallBlockProcess))]
		private async Task FirewallBlockProcess(NetworkConnectionInfo info)
		{
			try
			{
				var exe = Path.GetFileName(info.ProcessPath);
				if (!string.IsNullOrEmpty(exe) && await FirewallConfirmWarning())
				{
					var ruleName = await ShowInputDialog("Rule Name",
						"Enter a unique name for the new rule that should be added to Windows Firewall.",
						$"BLOCK {exe}");
					if (!string.IsNullOrEmpty(ruleName))
					{
						if (!ruleName.Contains("#ConnectionMgr"))
							ruleName += " #ConnectionMgr";

						if (!FirewallRuleAlreadyExists(ruleName))
						{
							var rule = FirewallManager.Instance.CreateApplicationRule(
								ruleName,
								FirewallAction.Block,
								info.ProcessPath
							);
							rule.Direction = FirewallDirection.Outbound;
							FirewallManager.Instance.Rules.Add(rule);

							_logger.Information($"Added rule '{ruleName}' for process '{exe}' to the Windows Firewall.");
							ShowInfo("Sucess", $"New rule for blocking {exe} added to Windows Firewall.");
						}
						else
						{
							_logger.Warning($"A Firewall rule with the name '{ruleName}' already exists, aborting.");
							ShowWarning("Rule already exists", "A Rule with this name already exists in your Windows Firewall configuration.");
						}
					}
				}
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "ConnectionVM::FirewallBlockProcess");
				ShowError(ex);
			}
		}

		private async Task<bool> FirewallConfirmWarning()
		{
			int nrOfWarnings = Settings.Default.NrOfConfirmGeneralWarningsFW;
			if (nrOfWarnings < 3)
			{
				Settings.Default.NrOfConfirmGeneralWarningsFW = nrOfWarnings + 1;
				Settings.Default.Save();

				return await ShowDialogYesNo("Important",
					"Altering the settings for Windows Firewall could result in unwanted results\nunless you're absolutely shure what you are doing.\n\nDo you really want to contine and add a new firewall rule?");
			}
			return true;
		}

		[RelayCommand(CanExecute = nameof(CanShowFirewall))]
		private void FirewallDummy(NetworkConnectionInfo info)
		{
			// nothing to see|do here^^
		}

		/// <summary>
		/// Does a rule with this name already exist in windows firewall?
		/// </summary>
		private bool FirewallRuleAlreadyExists(string ruleName)
		{
			var myRule = FirewallManager.Instance.Rules.SingleOrDefault(r => r.Name == ruleName);
			if (myRule != null)
			{
				_logger.Warning($"The Windows Firewall rule '{ruleName}' already exists and can't be added a second time.");
				ShowError(new Exception($"There already exists a rule with the name {ruleName}, please choose another name."));
				return true;
			}
			return false;
		}

		private async Task InitializeViewModel()
		{
			await RefreshConnectionsAsync();
			_isInitialized = true;
		}

		private bool IsSameExecutable(Process proc, string exePath)
		{
			try
			{
				return string.Equals(proc.MainModule?.FileName,
									 exePath,
									 StringComparison.OrdinalIgnoreCase);
			}
			catch (Exception ex)
			{
				_logger.Debug($"ConnectionsVM:IsSameExecutable => {ex.Message}");
				return false; // treat it as "not a match"
			}
		}

		[RelayCommand(CanExecute = nameof(CanKillProcess))]
		private async Task KillProcess(NetworkConnectionInfo info)
		{
			if (info != null)
			{
				var exe = info.ProcessPath;
				var exe2 = Path.GetFileName(exe);
				var ok = false;

				try
				{
					if (string.IsNullOrWhiteSpace(exe))
						return;

					await SetProgressAsync(true);

					if (!info.NormalizedProcessPath.StartsWith("PID:"))
					{
						ok = await KillProcessForExecuteable(info.NormalizedProcessPath);
					}
					else
					{
						int pID = Convert.ToInt32(info.ProcessPath?.Substring(4));
						ok = KillProcessAndChildrenByID(pID);
					}
				}
				catch (Exception ex)
				{
					_logger.Error(ex, $"ConnectionsVM:KillProcess({exe2})");
					ShowError(ex);
				}
				finally
				{
					if (ok)
						ShowInfo("Send the KILL signal.", "However, not all processes can be killed, even as Administrator.");

					await RefreshConnectionsAsync();
				}
			}
		}

		/// <summary>
		/// Kill a process, and all of its children, grandchildren, etc.
		/// </summary>
		/// <param name="pid">Process ID.</param>
		private bool KillProcessAndChildrenByID(int pid)
		{
			var ret = false;

			// Cannot close 'system idle process' and 'windows kernel'.
			if (pid == 0 || pid == 4)
				return false;

			ManagementObjectSearcher searcher =
				new ManagementObjectSearcher("Select * From Win32_Process Where ParentProcessID=" + pid);

			ManagementObjectCollection moc = searcher.Get();
			foreach (ManagementObject mo in moc)
			{
				ret = KillProcessAndChildrenByID(Convert.ToInt32(mo["ProcessID"]));
			}
			try
			{
				Process proc = Process.GetProcessById(pid);
				proc.CloseMainWindow();
				proc.Kill();
				ret = true;
			}
			catch (ArgumentException ae)
			{
				// Process already exited.
				ret = true;
				_logger.Warning(ae, $"ConnectionsVM::KillProcessAndChildren({pid}) ==> Process already exited, can't kill it therefore.");
			}
			return ret;
		}

		/// <summary>
		/// Kills a process for the given executeable.
		/// </summary>
		/// <param name="fullExeName">Full path to the *.EXE file</param>
		private async Task<bool> KillProcessForExecuteable(string fullExeName)
		{
			var ret = true;
			var procs = Process.GetProcesses()
				.Where(p => IsSameExecutable(p, fullExeName))
				.ToArray();

			if (procs.Length > 0)
			{
				CurrentSelection = null;
				OnPropertyChanged(nameof(CurrentSelection));
				Connections.Clear();

				foreach (var proc in procs)
				{
					try
					{
						proc.CloseMainWindow();
						proc.Kill();
						await SetProgressAsync(true);
					}
					catch (Exception ex)
					{
						ret = false;
						_logger.Warning(ex, $"ConnectionsVM:KillProcess({fullExeName}) => could not kill PID {proc.Id}");
					}
				}
				procs = null;
			}
			return ret;
		}

		[RelayCommand]
		private async Task RefreshConnection()
		{
			try
			{
				await SetProgressAsync(true); // Show progress indicator

				// Force an immediate refresh of connections
				await RefreshConnectionsAsync();

				_logger.Information("Connections refreshed successfully");
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "Error refreshing connection!");
			}
			finally
			{
				await SetProgressAsync(false); // Hide progress indicator
			}
		}

		private async Task RefreshConnectionsAsync()
		{
			await SetProgressAsync(true);
			try
			{
				_logger.Debug("ConnectionsVM::RefreshConnectionsAsync");

				CurrentSelection = null;
				OnPropertyChanged(nameof(CurrentSelection));

				// Run the enumeration on a thread pool thread – the API is blocking
				// (process/module lookups can take seconds). Host names are NOT resolved
				// here; the background service resolves them incrementally.
				var newConnections = await Task.Run(() => ConnectionCollector.GetAllOutgoingConnections());

				// Diff-based update – existing rows stay in place (no flickering).
				ApplyConnections(newConnections);
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "ConnectionsVM::RefreshConnectionsAsync");
				ShowError(ex);
			}
			finally
			{
				await SetProgressAsync(false);
			}
		}

		[RelayCommand(CanExecute = nameof(CanShowDetails))]
		private async Task ShowDetails(NetworkConnectionInfo info)
		{
			try
			{
				await SetProgressAsync(true);
				var chat = new OpenAiChatService();
				var prompt = @$"What is this Kind of Connection?
What known Application is associated with the Prozess?
What is this Prozess known for?
If a remote host name was provided, what is known about the host?
Is it dangerous?

'''info
Prozess (full path or PID): {info.NormalizedProcessPath}

Remote IP:     {info.RemoteAddress}
$RHN$
Remote Port:   {info.RemotePort}
Local IP:      {info.LocalAddress}
Local Port:    {info.LocalPort}
Network State: {info.State}
'''";

				if (!string.IsNullOrEmpty(info.RemoteHostName))
					prompt = prompt.Replace("$RHN$", $"Remote Host Name: {info.RemoteHostName}");
				else
					prompt = prompt.Replace("$RHN$", string.Empty);

				var answer = await chat.GetChatResponseAsync(prompt);
				await SetProgressAsync(false);

				if (!string.IsNullOrEmpty(answer))
					ShowAiOverview("AI Overview", answer);
				else
					ShowError(new Exception("Unable to invoke OpenAI API, please check your settings."));
			}
			catch (Exception ex)
			{
				await SetProgressAsync(false);
				_logger.Error(ex, "ConnectionsVM::ShowDetails");
				ShowError(ex);
			}
		}
	}
}