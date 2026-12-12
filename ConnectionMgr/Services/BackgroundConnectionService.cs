using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ConnectionMgr.Helpers;
using ConnectionMgr.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ConnectionMgr.Services
{
	public class BackgroundConnectionService : IHostedService
	{
		private readonly ILogger<BackgroundConnectionService> _logger;
		private readonly IServiceProvider _serviceProvider;
		private readonly CancellationTokenSource _cts = new();
		private readonly object _lock = new();
		private List<NetworkConnectionInfo> _currentConnections = new();
		private int _started;
		private CancellationTokenSource? _resolveCts;

		public BackgroundConnectionService(
			ILogger<BackgroundConnectionService> logger,
			IServiceProvider serviceProvider)
		{
			_logger = logger;
			_serviceProvider = serviceProvider;
		}

		public async Task StartAsync(CancellationToken stoppingToken)
		{
			// Guard against duplicate polling loops: the service is started once by the host,
			// and callers must not spawn additional loops on top of it.
			if (Interlocked.Exchange(ref _started, 1) == 1)
				return;

			using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _cts.Token);

			while (!linkedCts.Token.IsCancellationRequested)
			{
				try
				{
					// Cancel the previous DNS resolution so tasks don't pile up.
					_resolveCts?.Cancel();
					_resolveCts = new CancellationTokenSource();
					var resolveToken = _resolveCts.Token;

					// Stream connections one by one so the UI can render while the
					// collection is still being filled (no DNS in this path).
					var batch = new List<NetworkConnectionInfo>();
					await foreach (var conn in ConnectionCollector.StreamOutgoingConnections(linkedCts.Token))
					{
						batch.Add(conn);
						OnConnectionAdded?.Invoke(this, conn);
					}

					lock (_lock)
					{
						_currentConnections = batch;
					}

					// Signal the end of the batch so consumers can clean up stale items.
					OnCollectionCompleted?.Invoke(this, batch);

					// Resolve host names fire-and-forget in the background so the 15 s loop
					// never blocks on DNS. The 5-minute cache prevents repeated lookups.
					_ = ConnectionCollector.ResolveHostNamesAsync(
						batch,
						(conn, name) =>
						{
							_logger.LogDebug($"Service raising OnHostNameResolved: {conn.RemoteAddress} → {name}, subscribers={OnHostNameResolved?.GetInvocationList().Length ?? 0}");
							OnHostNameResolved?.Invoke(this, (conn, name));
						},
						resolveToken);
				}
				catch (OperationCanceledException)
				{
					break;
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "Error in background connection service");
				}

				// Wait for 15 seconds before next refresh
				try
				{
					await Task.Delay(TimeSpan.FromSeconds(15), linkedCts.Token);
				}
				catch (OperationCanceledException)
				{
					break;
				}
			}
		}

		public Task StopAsync(CancellationToken stoppingToken)
		{
			_cts.Cancel();
			_resolveCts?.Cancel();
			return Task.CompletedTask;
		}

		/// <summary>Raised for every connection as soon as it has been collected.</summary>
		public event EventHandler<NetworkConnectionInfo> OnConnectionAdded;

		/// <summary>Raised once per poll with the complete batch (for diff/cleanup).</summary>
		public event EventHandler<List<NetworkConnectionInfo>> OnCollectionCompleted;

		/// <summary>Raised per connection once its host name has been resolved (background thread).</summary>
		public event EventHandler<(NetworkConnectionInfo Connection, string HostName)> OnHostNameResolved;

		public List<NetworkConnectionInfo> GetCurrentConnections()
		{
			lock (_lock)
			{
				return _currentConnections.ToList();
			}
		}
	}
}
