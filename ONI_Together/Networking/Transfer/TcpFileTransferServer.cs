using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using ONI_Together.DebugTools;
using ONI_Together.ServerMode;
using Shared.Networking;
using Shared.Profiling;
using Shared.ServerMode;
using Shared.Time;

namespace ONI_Together.Networking.Transfer
{
	public class TcpFileTransferServer
	{
		private TcpListener _listener;
		private Thread _acceptThread;
		private volatile bool _running;
		private int _activeDownloads;
		private readonly ConcurrentDictionary<ulong, PendingTransfer> _pending = new ConcurrentDictionary<ulong, PendingTransfer>();
		private readonly DiagnosticLogRateLimiter<string> _acceptErrLimiter = new DiagnosticLogRateLimiter<string>(64);
		private readonly DiagnosticLogRateLimiter<(byte Kind, string Ip)> _handlerErrLimiter = new DiagnosticLogRateLimiter<(byte, string)>(128);
		private const byte HandlerErrMissing = 1;
		private const byte HandlerErrBadToken = 2;
		private const byte HandlerErrException = 3;

		private static readonly System.Collections.Generic.List<(IPAddress Address, IPAddress Mask)> CachedLocalSubnets = BuildLocalIpv4Subnets();

		private static System.Collections.Generic.List<(IPAddress Address, IPAddress Mask)> BuildLocalIpv4Subnets()
		{
			var list = new System.Collections.Generic.List<(IPAddress, IPAddress)>();
			try
			{
				foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
				{
					if (nic.OperationalStatus != OperationalStatus.Up)
						continue;
					// Exclude virtual tunnel/PPP adapters so ZeroTier/WireGuard/Tailscale WAN overlays are still paced.
					if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel
						|| nic.NetworkInterfaceType == NetworkInterfaceType.Ppp)
						continue;
					var props = nic.GetIPProperties();
					foreach (var ua in props.UnicastAddresses)
					{
						if (ua.Address != null && ua.IPv4Mask != null
							&& ua.Address.AddressFamily == AddressFamily.InterNetwork
							&& !IPAddress.IsLoopback(ua.Address))
						{
							list.Add((ua.Address, ua.IPv4Mask));
						}
					}
				}
			}
			catch { }
			return list;
		}

		private const long PendingTransferTtlTicks = 120L * TimeSpan.TicksPerSecond;

		private class PendingTransfer
		{
			public string FileName;
			public byte[] Data;
			public string Token;
			public long CreatedUtcTicks;
		}

		/// <summary>The TCP port the server is listening on, or 0 when stopped.</summary>
		public int Port { get; private set; }

		/// <summary>Starts the server on <paramref name="basePort"/> + 1, matching the LAN convention.</summary>
		public void Start(int basePort)
		{
			using var _ = Profiler.Scope();

			StartOnPort(basePort + 1);
		}

		/// <summary>Starts the server on an explicit TCP port.</summary>
		public void StartOnPort(int port)
		{
			using var _ = Profiler.Scope();

			if (port <= 0 || port > ushort.MaxValue)
				throw new ArgumentOutOfRangeException(nameof(port), port, "TCP file transfer port is out of range.");

			Stop();

			Port = port;
			// P1-10: Verify IPv4 port availability with ExclusiveAddressUse = true BEFORE binding DualMode [::]:port.
			// On Windows, DualMode TcpListener.Create() (ExclusiveAddressUse=false) silently succeeds over an
			// already-occupied IPv4 0.0.0.0:port; on Linux .NET, ExclusiveAddressUse=false enables SO_REUSEPORT.
			// ExclusiveAddressUse = true rejects live conflicts immediately while still allowing TIME_WAIT rebind on both OSes.
			try
			{
				using (var ipv4Probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
				{
					ipv4Probe.ExclusiveAddressUse = true;
					ipv4Probe.Bind(new IPEndPoint(IPAddress.Any, port));
				}
			}
			catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse || ex.SocketErrorCode == SocketError.AccessDenied)
			{
				Port = 0;
				throw;
			}
			catch
			{
				// Ignore non-conflict probe issues (e.g. IPv6-only host without IPv4 stack).
			}

			try
			{
				var dual = new TcpListener(IPAddress.IPv6Any, port);
				dual.Server.DualMode = true;
				dual.Server.ExclusiveAddressUse = true;
				dual.Start();
				_listener = dual;
			}
			catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse || ex.SocketErrorCode == SocketError.AccessDenied)
			{
				Port = 0;
				throw;
			}
			catch
			{
				var v4 = new TcpListener(IPAddress.Any, port);
				v4.Server.ExclusiveAddressUse = true;
				try
				{
					v4.Start();
				}
				catch
				{
					Port = 0;
					throw;
				}
				_listener = v4;
			}
			_running = true;

			_acceptThread = new Thread(AcceptLoop)
			{
				IsBackground = true,
				Name = "TcpFileTransfer_Accept"
			};
			_acceptThread.Start();

			DebugConsole.Log($"[TcpFileTransfer] Server started on port {port}");
		}

		/// <summary>
		/// Queues a save for one client and returns the one-time token the client must
		/// present when it connects.
		/// </summary>
		public string QueueTransfer(ulong clientId, string fileName, byte[] data)
		{
			using var _ = Profiler.Scope();

			PruneExpiredTransfers();
			string token = Guid.NewGuid().ToString("N");
			_pending[clientId] = new PendingTransfer
			{
				FileName = fileName,
				Data = data,
				Token = token,
				CreatedUtcTicks = System.DateTime.UtcNow.Ticks
			};
			DebugConsole.Log(string.Format(
				CultureInfo.InvariantCulture,
				"[TcpFileTransfer] Queued transfer '{0}' ({1} bytes, {2:F1} KiB) for conn={3}",
				fileName,
				data.Length,
				data.Length / 1024.0,
				clientId));
			return token;
		}

		/// <summary>Evicts abandoned pending transfers older than 120s so 15-50 MB LOH save buffers cannot leak.</summary>
		public void PruneExpiredTransfers()
		{
			if (_pending.IsEmpty)
				return;

			long nowTicks = System.DateTime.UtcNow.Ticks;
			long cutoff = nowTicks - PendingTransferTtlTicks;
			foreach (var kv in _pending)
			{
				if (kv.Value != null && kv.Value.CreatedUtcTicks < cutoff)
				{
					if (_pending.TryRemove(kv.Key, out var expired) && expired != null)
					{
						double ageSec = (nowTicks - expired.CreatedUtcTicks) / (double)TimeSpan.TicksPerSecond;
						DebugConsole.LogWarning(string.Format(
							CultureInfo.InvariantCulture,
							"[TcpFileTransfer] Expired uncollected transfer '{0}' ({1} bytes) for conn={2} after {3:F1}s",
							expired.FileName,
							expired.Data?.Length ?? 0,
							kv.Key,
							ageSec));
					}
				}
			}
		}

		/// <summary>Drops a queued transfer, for example when the start packet could not be sent.</summary>
		public void CancelTransfer(ulong clientId)
		{
			using var _ = Profiler.Scope();

			_pending.TryRemove(clientId, out var _removed);
		}

		/// <summary>
		/// Atomically claims and removes a queued pending transfer (e.g. when a client falls back to UDP
		/// after TCP connect times out), avoiding a second full-world save freeze on the host.
		/// </summary>
		public bool TryTakePendingTransfer(ulong clientId, out string fileName, out byte[] data)
		{
			PruneExpiredTransfers();
			if (_pending.TryRemove(clientId, out var transfer) && transfer != null && transfer.Data != null && transfer.Data.Length > 0)
			{
				fileName = transfer.FileName;
				data = transfer.Data;
				return true;
			}
			fileName = null;
			data = null;
			return false;
		}

		private void AcceptLoop()
		{
			while (_running)
			{
				using var _ = Profiler.Scope();

				try
				{
					TcpClient client = _listener.AcceptTcpClient();
					Thread handler = new Thread(() => HandleClient(client))
					{
						IsBackground = true,
						Name = "TcpFileTransfer_Handler"
					};
					handler.Start();
				}
				catch (SocketException) when (!_running)
				{
					break;
				}
				catch (Exception ex)
				{
					if (_running && _acceptErrLimiter.ShouldEmit(ex.GetType().Name, MonotonicClock.Seconds, 5.0, out int suppressed))
						DebugConsole.LogError($"[TcpFileTransfer] Accept error: {ex.GetType().Name}: {DedicatedHealthFormatter.SanitizeInline(ex.Message, 160)}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}", false);
				}
			}
		}

		private static string FormatRemoteEndPoint(TcpClient client, out string ipOnly)
		{
			ipOnly = "?";
			try
			{
				if (client?.Client?.RemoteEndPoint is IPEndPoint ep)
				{
					ipOnly = ep.Address != null ? ep.Address.ToString() : "?";
					return ep.ToString();
				}
				return client?.Client?.RemoteEndPoint?.ToString() ?? "?";
			}
			catch
			{
				return "?";
			}
		}

		private void HandleClient(TcpClient client)
		{
			using var _ = Profiler.Scope();

			string remoteEp = FormatRemoteEndPoint(client, out string remoteIp);
			ulong clientId = 0;
			string fileName = string.Empty;
			int totalBytes = 0;
			int offset = 0;
			bool authenticated = false;
			var handlerSw = Stopwatch.StartNew();
			Stopwatch sendSw = null;

			try
			{
				using (client)
				{
					client.SendBufferSize = 65536;
					NetworkStream stream = client.GetStream();
					stream.ReadTimeout = 10000;
					stream.WriteTimeout = 30000;
					PruneExpiredTransfers();

					byte[] idBuffer = ReadExact(stream, 8);
					clientId = BitConverter.ToUInt64(idBuffer, 0);

					byte[] tokenLengthBuffer = ReadExact(stream, 4);
					int tokenLength = BitConverter.ToInt32(tokenLengthBuffer, 0);
					if (tokenLength < 0 || tokenLength > 256)
						throw new IOException("Invalid transfer token length.");

					string token = Encoding.UTF8.GetString(ReadExact(stream, tokenLength));

					PendingTransfer transfer;
					if (!_pending.TryGetValue(clientId, out transfer))
					{
						if (_handlerErrLimiter.ShouldEmit((HandlerErrMissing, remoteIp), MonotonicClock.Seconds, 5.0, out int suppressed))
							DebugConsole.LogWarning($"[TcpFileTransfer] No pending transfer for conn={clientId} ip={remoteEp}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
						return;
					}

					if (!string.Equals(transfer.Token, token, StringComparison.Ordinal))
					{
						// Do not consume the real transfer when a peer guesses the id.
						if (_handlerErrLimiter.ShouldEmit((HandlerErrBadToken, remoteIp), MonotonicClock.Seconds, 5.0, out int suppressed))
							DebugConsole.LogWarning($"[TcpFileTransfer] Invalid transfer token for conn={clientId} ip={remoteEp}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
						return;
					}

					authenticated = true;
					fileName = transfer.FileName ?? string.Empty;
					byte[] payload = transfer.Data ?? Array.Empty<byte>();
					string safeFileName = DedicatedHealthFormatter.SanitizeInline(fileName, 120, "<unnamed>");
					_pending.TryRemove(clientId, out var _removed);
					DebugConsole.Log($"[TcpFileTransfer] Starting download '{safeFileName}' ({payload.Length} bytes) for conn={clientId} ip={remoteEp}");

					byte[] fileNameBytes = Encoding.UTF8.GetBytes(fileName);
					byte[] fileNameLenBytes = BitConverter.GetBytes(fileNameBytes.Length);
					byte[] fileSizeBytes = BitConverter.GetBytes(payload.Length);

					stream.Write(fileNameLenBytes, 0, 4);
					stream.Write(fileNameBytes, 0, fileNameBytes.Length);
					stream.Write(fileSizeBytes, 0, 4);

					// P2-2: Pace chunk writes on dedicated servers so 3-5 MB hot-join save downloads
					// never saturate a home uplink or spike online players' RTT (0 = unlimited for direct LAN).
					// Only exempt loopback or same local NIC IPv4 subnet (not remote RFC1918 VPN tunnels), and
					// coordinate TCP cap with live UDP gameplay bandwidth so online teammates stay lag-free.
					IPAddress remoteAddr = (client.Client?.RemoteEndPoint as IPEndPoint)?.Address;
					bool isLanPeer = TcpTransferPacer.IsSameLanSubnetOrLoopback(remoteAddr, CachedLocalSubnets);
					int baseServerCap = (MultiplayerSession.IsDedicatedServer && !isLanPeer)
						? DedicatedServerConfig.Current.TcpTransferMaxBytesPerSecond
						: 0;
					int totalUploadCap = DedicatedServerConfig.Current.BandwidthCapBytesPerSecTotal;
					int otherActivePlayers = Math.Max(0, MultiplayerSession.RemotePlayerCount - 1);
					int currentUdpOutBps = (int)Math.Max(0f, NetworkConfig.TransportServer?.OutgoingBandwidth ?? 0f);
					int serverCapBytesPerSec = TcpTransferPacer.ComputeCoordinatedTcpCap(
						baseServerCap,
						totalUploadCap,
						currentUdpOutBps,
						otherActivePlayers);
					totalBytes = payload.Length;
					offset = 0;
					int activeAtStart = Interlocked.Increment(ref _activeDownloads);
					try
					{
						sendSw = Stopwatch.StartNew();
						while (offset < totalBytes && _running)
						{
							int activeNow = Math.Max(1, Volatile.Read(ref _activeDownloads));
							int maxBytesPerSec = TcpTransferPacer.ComputePerClientCap(serverCapBytesPerSec, activeNow);
							int chunk = TcpTransferPacer.ComputeChunkSize(maxBytesPerSec, totalBytes - offset);
							stream.Write(payload, offset, chunk);
							offset += chunk;

							if (serverCapBytesPerSec > 0 && maxBytesPerSec > 0 && offset < totalBytes)
							{
								int sleepMs = TcpTransferPacer.ComputeSleepMilliseconds(offset, sendSw.Elapsed.TotalSeconds, maxBytesPerSec);
								if (sleepMs > 0)
									Thread.Sleep(sleepMs);
							}
						}
						stream.Flush();

						double sendSec = Math.Max(0.0001, sendSw.Elapsed.TotalSeconds);
						double kbps = DedicatedHealthFormatter.ComputeKBps(offset, sendSec);
						double mbps = DedicatedHealthFormatter.ComputeMbps(offset, sendSec);
						string capLabel = serverCapBytesPerSec <= 0
							? (isLanPeer ? "unlimited-lan" : "unlimited")
							: (serverCapBytesPerSec >= 1024
								? string.Format(CultureInfo.InvariantCulture, "{0}KB/s/{1}x", serverCapBytesPerSec / 1024, activeAtStart)
								: string.Format(CultureInfo.InvariantCulture, "{0}B/s/{1}x", serverCapBytesPerSec, activeAtStart));
						if (offset < totalBytes)
						{
							DebugConsole.LogWarning(string.Format(
								CultureInfo.InvariantCulture,
								"[TcpFileTransfer] Incomplete send '{0}' conn={1} ip={2} bytes={3}/{4} duration={5:F2}s throughput={6:F1}KB/s ({7:F2}Mbps) cap={8}",
								safeFileName,
								clientId,
								remoteEp,
								offset,
								totalBytes,
								sendSec,
								kbps,
								mbps,
								capLabel));
						}
						else
						{
							DebugConsole.Log(string.Format(
								CultureInfo.InvariantCulture,
								"[TcpFileTransfer] Sent '{0}' conn={1} ip={2} bytes={3}/{4} ({5:F1} KiB) duration={6:F2}s throughput={7:F1}KB/s ({8:F2}Mbps) cap={9}",
								safeFileName,
								clientId,
								remoteEp,
								offset,
								totalBytes,
								totalBytes / 1024.0,
								sendSec,
								kbps,
								mbps,
								capLabel));
						}
					}
					finally
					{
						Interlocked.Decrement(ref _activeDownloads);
					}
				}
			}
			catch (Exception ex)
			{
				double elapsedSec = Math.Max(0.001, (sendSw != null && offset > 0 ? sendSw : handlerSw).Elapsed.TotalSeconds);
				double kbps = offset > 0 ? DedicatedHealthFormatter.ComputeKBps(offset, elapsedSec) : 0.0;
				var sockEx = ex as SocketException ?? ex.InnerException as SocketException;
				string sockErr = sockEx != null ? sockEx.SocketErrorCode.ToString() : "None";
				int suppressed = 0;
				if (authenticated || _handlerErrLimiter.ShouldEmit((HandlerErrException, remoteIp), MonotonicClock.Seconds, 5.0, out suppressed))
				{
					DebugConsole.LogError(string.Format(
						CultureInfo.InvariantCulture,
						"[TcpFileTransfer] Transfer error: conn={0} ip={1} file='{2}' sent={3}/{4} duration={5:F2}s throughput={6:F1}KB/s socketErr={7} err={8}: {9}{10}",
						clientId,
						remoteEp,
						DedicatedHealthFormatter.SanitizeInline(fileName, 120, ""),
						offset,
						totalBytes,
						elapsedSec,
						kbps,
						sockErr,
						ex.GetType().Name,
						DedicatedHealthFormatter.SanitizeInline(ex.Message, 160),
						DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)), false);
				}
			}
		}

		private static byte[] ReadExact(NetworkStream stream, int count)
		{
			byte[] buffer = new byte[count];
			int read = 0;
			while (read < count)
			{
				int n = stream.Read(buffer, read, count - read);
				if (n == 0)
					throw new IOException("Connection closed while reading");
				read += n;
			}
			return buffer;
		}

		public void Stop()
		{
			using var _ = Profiler.Scope();

			if (!_running && _listener == null)
				return;

			_running = false;
			Port = 0;

			try
			{
				_listener?.Stop();
			}
			catch (Exception) { }

			_listener = null;
			_pending.Clear();
			_acceptErrLimiter.Clear();
			_handlerErrLimiter.Clear();
			DebugConsole.Log("[TcpFileTransfer] Server stopped");
		}
	}
}
