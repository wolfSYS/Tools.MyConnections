using System.ComponentModel;
using System.Diagnostics.Eventing.Reader;
using System.Net;
using System.Runtime.CompilerServices;
using ConnectionMgr.ExtensionMethods;

namespace ConnectionMgr.Models
{
	public class NetworkConnectionInfo : INotifyPropertyChanged
	{
		public event PropertyChangedEventHandler? PropertyChanged;

		private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
			=> PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
		public IPAddress? LocalAddress
		{
			get; set;
		}

		public int LocalPort
		{
			get; set;
		}

		/// <summary>
		/// Full path to the .exe
		/// </summary>
		public string? ProcessPath
		{
			get; set;
		}

		public string? NormalizedProcessPath
		{
			get
			{
				if (!string.IsNullOrEmpty(ProcessPath))
				{
					if (string.Equals(ProcessPath, "PID:0", StringComparison.OrdinalIgnoreCase))
						return ProcessPath + " (System Idle Process)";
					else if (string.Equals(ProcessPath, "PID:4", StringComparison.OrdinalIgnoreCase))
						return ProcessPath + " (Windows Kernel)";
					else
						return ProcessPath;
				}
				else
					return ProcessPath;
			}
		}

		/// <summary>
		/// TCP or UDP
		/// </summary>
		public string? Protocol
		{
			get; set;
		}

		public IPAddress? RemoteAddress
		{
			get; set;
		}

		public int RemotePort
		{
			get; set;
		}

		public string RemoteConnection
		{
			get => string.IsNullOrEmpty(RemoteHostName)
				? (RemoteAddress?.ToString() ?? "") + RemotePort
				: RemoteHostName + " : " + RemotePort;
		}

		// Pre-resolved by ConnectionCollector on a background thread so that UI bindings
		// never trigger a blocking DNS lookup. Falls back to the IP address (never to a
		// blocking lookup) until the hostname has been resolved.
		private string? _remoteHostName;

		/// <summary>True once a host name has actually been resolved (not just the IP fallback).</summary>
		public bool HasResolvedHostName => _remoteHostName != null;

		public string RemoteHostName
		{
			get => _remoteHostName ?? RemoteAddress?.ToString() ?? string.Empty;
			set
			{
				if (_remoteHostName == value)
					return;
				_remoteHostName = value;
				OnPropertyChanged(nameof(RemoteHostName));
				OnPropertyChanged(nameof(RemoteConnection));
			}
		}

		public string LocalConnection
		{
			get
			{
				return LocalAddress?.ToString() + " : " + LocalPort.ToString();
			}
		}

		public string StateProtInfo
		{
			get
			{
				string ret = Protocol;
				if (!string.IsNullOrEmpty(State))
					ret += " / " + State;

				return ret;
			}
		}

		/// <summary>
		/// “Established”, “Close‑wait”, etc.
		/// </summary>
		public string? State
		{
			get; set;
		}
	}
}