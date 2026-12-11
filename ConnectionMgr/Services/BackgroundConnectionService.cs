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
					var connections = await Task.Run(() => ConnectionCollector.GetAllOutgoingConnections(), linkedCts.Token);
					lock (_lock)
					{
						_currentConnections = connections;
					}
					// Notify UI to update
					OnConnectionsUpdated?.Invoke(this, connections);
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
			return Task.CompletedTask;
		}

		public event EventHandler<List<NetworkConnectionInfo>> OnConnectionsUpdated;

		public List<NetworkConnectionInfo> GetCurrentConnections()
		{
			lock (_lock)
			{
				return _currentConnections.ToList();
			}
		}
	}
}
