using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using ConnectionMgr.ExtensionMethods;
using ConnectionMgr.Interfaces;
using ConnectionMgr.Models;
using ConnectionMgr.Properties;
using Microsoft.Extensions.DependencyInjection;

namespace ConnectionMgr.Helpers
{
	public static class ConnectionCollector
	{
		private const int AF_INET = 2;    // IPv4
		private const int AF_INET6 = 23;  // IPv6
		private static ILoggerService _logger => App.Services.GetRequiredService<ILoggerService>();

		/// <summary>
		/// Enumerates every outbound TCP/UDP connection on the machine.
		/// Host names are NOT resolved here – use <see cref="ResolveHostNamesAsync"/>
		/// separately so that slow DNS never blocks the connection list.
		/// </summary>
		public static List<NetworkConnectionInfo> GetAllOutgoingConnections()
		{
			var result = new List<NetworkConnectionInfo>();

			foreach (var conn in StreamOutgoingConnections().ToBlockingEnumerable())
				result.Add(conn);

			return result.OrderBy(con => con.ProcessPath).ToList();
		}

		/// <summary>
		/// Streams every outbound TCP/UDP connection one by one (TCP4 → TCP6 → UDP4 → UDP6)
		/// so that consumers can render the list while it is still being filled.
		/// </summary>
		public static async IAsyncEnumerable<NetworkConnectionInfo> StreamOutgoingConnections(
			[EnumeratorCancellation] CancellationToken ct = default)
		{
			// ----------------------- TCP connections -----------------------
			if (Settings.Default.CaptureTCP4)
			{
				foreach (var conn in GetTcpConnectionsVer4())
				{
					ct.ThrowIfCancellationRequested();
					yield return conn;
				}
			}

			if (Settings.Default.CaptureTCP6)
			{
				foreach (var conn in GetTcpConnectionsVer6())
				{
					ct.ThrowIfCancellationRequested();
					yield return conn;
				}
			}

			// ----------------------- UDP connections -----------------------
			if (Settings.Default.CaptureUDP4)
			{
				foreach (var conn in GetUdpConnectionsVer4())
				{
					ct.ThrowIfCancellationRequested();
					yield return conn;
				}
			}

			if (Settings.Default.CaptureUDP6)
			{
				foreach (var conn in GetUdpConnectionsVer6())
				{
					ct.ThrowIfCancellationRequested();
					yield return conn;
				}
			}
		}

		// Upper bound for a single reverse-DNS lookup. A slow/unreachable DNS server must
		// not stall the whole refresh cycle.
		private static readonly TimeSpan HostNameLookupTimeout = TimeSpan.FromSeconds(2);

		/// <summary>
		/// Resolves host names for the given connections in the background and invokes
		/// <paramref name="onResolved"/> for every successfully resolved connection.
		/// Never blocks the caller's UI thread; on timeout the lookup is simply left
		/// running (the 5-minute cache in <see cref="ConnectionMgr.ExtensionMethods.IpAddressExtensions"/>
		/// will be filled afterwards).
		/// </summary>
		public static async Task ResolveHostNamesAsync(
			IReadOnlyList<NetworkConnectionInfo> connections,
			Action<NetworkConnectionInfo, string> onResolved,
			CancellationToken ct = default)
		{
			var targets = connections
				.Where(c => c.RemoteAddress is { } ra && ra.IsPublic())
				.ToList();

			await Parallel.ForEachAsync(
				targets,
				new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
				async (conn, token) =>
				{
					try
					{
						// GetHostName() uses the 5-minute cache; on a cache hit it returns
						// immediately, otherwise it performs a blocking DNS lookup (which
						// runs here on thread-pool threads).
						var lookup = Task.Run(() => conn.RemoteAddress!.GetHostName(), token);
						var completed = await Task.WhenAny(lookup, Task.Delay(HostNameLookupTimeout, token));
						if (completed == lookup)
						{
							var name = await lookup;
							if (!string.IsNullOrEmpty(name))
							{
								_logger.Debug($"Resolved {conn.RemoteAddress} → {name}");
								onResolved(conn, name);
							}
						}
						// On timeout: leave the lookup running in the background – the cache
						// will be filled afterwards and the next pass picks it up.
					}
					catch (OperationCanceledException cancEx) 
					{
						_logger.Error(cancEx, "ConnectionCollector::ResolveHostNamesAsync");
					}
					catch (Exception ex)
					{
						_logger.Error(ex, "ConnectionCollector::ResolveHostNamesAsync");
					}
				});
		}

		private static string GetProcessPath(int pid)
		{
			try
			{
				// Try the high‑level API first – it works for most processes
				var proc = Process.GetProcessById(pid);
				return proc.MainModule?.FileName ?? $"PID:{pid}";
			}
			catch
			{
				// If the process has already exited or we lack rights, fall back to native call
				var h = NativeMethods.OpenProcess(NativeMethods.ProcessAccessFlags.QueryLimitedInformation, false, pid);
				if (h == IntPtr.Zero)
					return $"PID:{pid}";
				try
				{
					var sb = new StringBuilder(260);
					int size = sb.Capacity;
					if (NativeMethods.QueryFullProcessImageName(h, 0, sb, ref size))
						return sb.ToString();
					return $"PID:{pid}";
				}
				finally
				{
					NativeMethods.CloseHandle(h);
				}
			}
		}

		/* ------------------------------------------------------------------ *
		 *  TCP – IPv4                                                       *
		 * ------------------------------------------------------------------ */
		private static List<NetworkConnectionInfo> GetTcpConnectionsVer4()
		{
			var result = new List<NetworkConnectionInfo>();

			int buffSize = 0;
			int ret = NativeMethods.GetExtendedTcpTable(IntPtr.Zero, ref buffSize, true, AF_INET,
				NativeMethods.TcpTableClass.TCP_TABLE_OWNER_PID_ALL, 0);

			if (ret != 122) // 122 == ERROR_INSUFFICIENT_BUFFER
				throw new Win32Exception(ret);

			var ptr = Marshal.AllocHGlobal(buffSize);
			try
			{
				ret = NativeMethods.GetExtendedTcpTable(ptr, ref buffSize, true, AF_INET,
					NativeMethods.TcpTableClass.TCP_TABLE_OWNER_PID_ALL, 0);

				if (ret != 0)
					throw new Win32Exception(ret);

				// The first DWORD is the number of entries
				int entries = Marshal.ReadInt32(ptr);
				IntPtr rowPtr = IntPtr.Add(ptr, sizeof(int));

				for (int i = 0; i < entries; i++)
				{
					var row = Marshal.PtrToStructure<NativeMethods.MIB_TCPROW_OWNER_PID>(rowPtr);

					// We only care about outbound sockets – those with a *remote* address
					if (row.remoteAddr == 0)   // 0.0.0.0 means listening or not yet connected
					{
						rowPtr = IntPtr.Add(rowPtr, Marshal.SizeOf<NativeMethods.MIB_TCPROW_OWNER_PID>());
						continue;
					}

					var info = new NetworkConnectionInfo
					{
						Protocol = "TCP4",
						LocalAddress = new IPAddress(row.localAddr),
						LocalPort = (ushort)IPAddress.NetworkToHostOrder((short)row.localPort),
						RemoteAddress = new IPAddress(row.remoteAddr),
						RemotePort = (ushort)IPAddress.NetworkToHostOrder((short)row.remotePort),
						State = TcpStateToString(row.state),
						ProcessPath = GetProcessPath((int)row.owningPid)
					};

					result.Add(info);

					rowPtr = IntPtr.Add(rowPtr, Marshal.SizeOf<NativeMethods.MIB_TCPROW_OWNER_PID>());
				}
			}
			finally
			{
				Marshal.FreeHGlobal(ptr);
			}
			return result;
		}

		/* ------------------------------------------------------------------ *
		 *  TCP – IPv6                                                        *
		 * ------------------------------------------------------------------ */
		private static List<NetworkConnectionInfo> GetTcpConnectionsVer6()
		{
			var result = new List<NetworkConnectionInfo>();
			int buffSize = 0;

			int ret = NativeMethods.GetExtendedTcpTable(IntPtr.Zero, ref buffSize, true,
				AF_INET6, NativeMethods.TcpTableClass.TCP_TABLE_OWNER_PID_ALL, 0);

			if (ret != 122) // 122 == ERROR_INSUFFICIENT_BUFFER
				throw new Win32Exception(ret);

			var ptr = Marshal.AllocHGlobal(buffSize);
			try
			{
				ret = NativeMethods.GetExtendedTcpTable(ptr, ref buffSize, true,
					AF_INET6, NativeMethods.TcpTableClass.TCP_TABLE_OWNER_PID_ALL, 0);

				if (ret != 0)
					throw new Win32Exception(ret);

				int entries = Marshal.ReadInt32(ptr);
				IntPtr rowPtr = IntPtr.Add(ptr, sizeof(int));

				for (int i = 0; i < entries; i++)
				{
					var row = Marshal.PtrToStructure<NativeMethods.MIB_TCP6ROW_OWNER_PID>(rowPtr);

					// Outbound only (remote address not zero)
					if (IsZeroIPv6(row.remoteAddr))
					{
						rowPtr = IntPtr.Add(rowPtr, Marshal.SizeOf<NativeMethods.MIB_TCP6ROW_OWNER_PID>());
						continue;
					}

					var info = new NetworkConnectionInfo
					{
						Protocol = "TCP6",
						LocalAddress = new IPAddress(row.localAddr),
						LocalPort = (ushort)IPAddress.NetworkToHostOrder((short)row.localPort),
						RemoteAddress = new IPAddress(row.remoteAddr),
						RemotePort = (ushort)IPAddress.NetworkToHostOrder((short)row.remotePort),
						State = TcpStateToString(row.state),
						ProcessPath = GetProcessPath((int)row.owningPid)
					};

					result.Add(info);
					rowPtr = IntPtr.Add(rowPtr, Marshal.SizeOf<NativeMethods.MIB_TCP6ROW_OWNER_PID>());
				}
			}
			finally
			{
				Marshal.FreeHGlobal(ptr);
			}

			return result;
		}

		/* ------------------------------------------------------------------ *
		 *  UDP – IPv4                                                        *
		 * ------------------------------------------------------------------ */
		private static List<NetworkConnectionInfo> GetUdpConnectionsVer4()
		{
			var result = new List<NetworkConnectionInfo>();

			int buffSize = 0;
			int ret = NativeMethods.GetExtendedUdpTable(IntPtr.Zero, ref buffSize, true, AF_INET,
				NativeMethods.UdpTableClass.UDP_TABLE_OWNER_PID, 0);

			if (ret != 122)
				throw new Win32Exception(ret);

			var ptr = Marshal.AllocHGlobal(buffSize);
			try
			{
				ret = NativeMethods.GetExtendedUdpTable(ptr, ref buffSize, true, AF_INET,
					NativeMethods.UdpTableClass.UDP_TABLE_OWNER_PID, 0);

				if (ret != 0)
					throw new Win32Exception(ret);

				// First DWORD: number of entries
				int entries = Marshal.ReadInt32(ptr);
				IntPtr rowPtr = IntPtr.Add(ptr, sizeof(int));

				for (int i = 0; i < entries; i++)
				{
					var row = Marshal.PtrToStructure<NativeMethods.MIB_UDPROW_OWNER_PID>(rowPtr);

					// UDP is connectionless Unfortunately the API doesn't give the remote port/address for UDP, so we leave those fields empty.
					var info = new NetworkConnectionInfo
					{
						Protocol = "UDP4",
						LocalAddress = new IPAddress(row.localAddr),
						LocalPort = (ushort)IPAddress.NetworkToHostOrder((short)row.localPort),
						RemoteAddress = IPAddress.None,
						RemotePort = 0,
						State = "",   // UDP has no TCP‑style state
						ProcessPath = GetProcessPath((int)row.owningPid)
					};

					result.Add(info);

					rowPtr = IntPtr.Add(rowPtr, Marshal.SizeOf<NativeMethods.MIB_UDPROW_OWNER_PID>());
				}
			}
			finally
			{
				Marshal.FreeHGlobal(ptr);
			}

			return result;
		}

		/* ------------------------------------------------------------------ *
		 *  UDP – IPv6                                                        *
		 * ------------------------------------------------------------------ */
		private static List<NetworkConnectionInfo> GetUdpConnectionsVer6()
		{
			var result = new List<NetworkConnectionInfo>();
			int buffSize = 0;

			int ret = NativeMethods.GetExtendedUdpTable(IntPtr.Zero, ref buffSize, true,
				AF_INET6, NativeMethods.UdpTableClass.UDP_TABLE_OWNER_PID, 0);

			if (ret != 122)
				throw new Win32Exception(ret);

			var ptr = Marshal.AllocHGlobal(buffSize);
			try
			{
				ret = NativeMethods.GetExtendedUdpTable(ptr, ref buffSize, true,
					AF_INET6, NativeMethods.UdpTableClass.UDP_TABLE_OWNER_PID, 0);

				if (ret != 0)
					throw new Win32Exception(ret);

				int entries = Marshal.ReadInt32(ptr);
				IntPtr rowPtr = IntPtr.Add(ptr, sizeof(int));

				for (int i = 0; i < entries; i++)
				{
					var row = Marshal.PtrToStructure<NativeMethods.MIB_UDP6ROW_OWNER_PID>(rowPtr);

					// Remote address is not available – we only keep the “local” end
					var info = new NetworkConnectionInfo
					{
						Protocol = "UDP6",
						LocalAddress = new IPAddress(row.localAddr),
						LocalPort = (ushort)IPAddress.NetworkToHostOrder((short)row.localPort),
						RemoteAddress = IPAddress.IPv6None,   // no remote end‑point for UDP‑6
						RemotePort = 0,
						State = null,
						ProcessPath = GetProcessPath((int)row.owningPid)
					};

					result.Add(info);
					rowPtr = IntPtr.Add(rowPtr, Marshal.SizeOf<NativeMethods.MIB_UDP6ROW_OWNER_PID>());
				}
			}
			finally
			{
				Marshal.FreeHGlobal(ptr);
			}

			return result;
		}

		// -------------------------------------------------------------------- Helpers --------------------------------------------------------------------
		private static string TcpStateToString(uint state)
		{
			// MIB_TCP_STATE
			return state switch
			{
				1 => "CLOSED",
				2 => "LISTEN",
				3 => "SYN_SENT",
				4 => "SYN_RECEIVED",
				5 => "ESTABLISHED",
				6 => "FIN_WAIT_1",
				7 => "FIN_WAIT_2",
				8 => "CLOSE_WAIT",
				9 => "CLOSING",
				10 => "LAST_ACK",
				11 => "TIME_WAIT",
				12 => "DELETE_TCB",
				_ => $"UNKNOWN({state})"
			};
		}

		private static bool IsZeroIPv6(byte[] addr) => addr.All(b => b == 0);
	}
}