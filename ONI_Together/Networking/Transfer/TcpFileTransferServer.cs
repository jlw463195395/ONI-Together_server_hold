using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using ONI_Together.DebugTools;
using ONI_Together.ServerMode;
using Shared.Networking;
using Shared.Profiling;

namespace ONI_Together.Networking.Transfer
{
	public class TcpFileTransferServer
	{
		private TcpListener _listener;
		private Thread _acceptThread;
		private volatile bool _running;
		private int _activeDownloads;
		private readonly ConcurrentDictionary<ulong, PendingTransfer> _pending = new ConcurrentDictionary<ulong, PendingTransfer>();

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
			DebugConsole.Log($"[TcpFileTransfer] Queued transfer '{fileName}' ({data.Length} bytes) for client {clientId}");
			return token;
		}

		/// <summary>Evicts abandoned pending transfers older than 120s so 15-50 MB LOH save buffers cannot leak.</summary>
		public void PruneExpiredTransfers()
		{
			if (_pending.IsEmpty)
				return;

			long cutoff = System.DateTime.UtcNow.Ticks - PendingTransferTtlTicks;
			foreach (var kv in _pending)
			{
				if (kv.Value != null && kv.Value.CreatedUtcTicks < cutoff)
				{
					_pending.TryRemove(kv.Key, out var _);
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
					if (_running)
						DebugConsole.LogError($"[TcpFileTransfer] Accept error: {ex.Message}", false);
				}
			}
		}

		private void HandleClient(TcpClient client)
		{
			using var _ = Profiler.Scope();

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
					ulong clientId = BitConverter.ToUInt64(idBuffer, 0);

					byte[] tokenLengthBuffer = ReadExact(stream, 4);
					int tokenLength = BitConverter.ToInt32(tokenLengthBuffer, 0);
					if (tokenLength < 0 || tokenLength > 256)
						throw new IOException("Invalid transfer token length.");

					string token = Encoding.UTF8.GetString(ReadExact(stream, tokenLength));

					DebugConsole.Log($"[TcpFileTransfer] Client {clientId} connected for download");

					PendingTransfer transfer;
					if (!_pending.TryGetValue(clientId, out transfer))
					{
						DebugConsole.LogWarning($"[TcpFileTransfer] No pending transfer for client {clientId}");
						return;
					}

					if (!string.Equals(transfer.Token, token, StringComparison.Ordinal))
					{
						// Do not consume the real transfer when a peer guesses the id.
						DebugConsole.LogWarning($"[TcpFileTransfer] Invalid transfer token for client {clientId}");
						return;
					}

					_pending.TryRemove(clientId, out var _removed);

					byte[] fileNameBytes = Encoding.UTF8.GetBytes(transfer.FileName);
					byte[] fileNameLenBytes = BitConverter.GetBytes(fileNameBytes.Length);
					byte[] fileSizeBytes = BitConverter.GetBytes(transfer.Data.Length);

					stream.Write(fileNameLenBytes, 0, 4);
					stream.Write(fileNameBytes, 0, fileNameBytes.Length);
					stream.Write(fileSizeBytes, 0, 4);

					// P2-2: Pace chunk writes on dedicated servers so 3-5 MB hot-join save downloads
					// never saturate a home uplink or spike online players' RTT (0 = unlimited for LAN).
					// Share the server-wide cap across concurrent active downloads so coalesced joins stay within cap.
					int serverCapBytesPerSec = MultiplayerSession.IsDedicatedServer
						? DedicatedServerConfig.Current.TcpTransferMaxBytesPerSecond
						: 0;
					int totalBytes = transfer.Data.Length;
					int offset = 0;
					int activeAtStart = Interlocked.Increment(ref _activeDownloads);
					try
					{
						var sw = serverCapBytesPerSec > 0 ? Stopwatch.StartNew() : null;
						while (offset < totalBytes && _running)
						{
							int activeNow = Math.Max(1, Volatile.Read(ref _activeDownloads));
							int maxBytesPerSec = TcpTransferPacer.ComputePerClientCap(serverCapBytesPerSec, activeNow);
							int chunk = TcpTransferPacer.ComputeChunkSize(maxBytesPerSec, totalBytes - offset);
							stream.Write(transfer.Data, offset, chunk);
							offset += chunk;

							if (sw != null && maxBytesPerSec > 0 && offset < totalBytes)
							{
								int sleepMs = TcpTransferPacer.ComputeSleepMilliseconds(offset, sw.Elapsed.TotalSeconds, maxBytesPerSec);
								if (sleepMs > 0)
									Thread.Sleep(sleepMs);
							}
						}
						stream.Flush();

						DebugConsole.Log($"[TcpFileTransfer] Sent '{transfer.FileName}' ({offset}/{totalBytes} bytes, cap={(serverCapBytesPerSec > 0 ? $"{serverCapBytesPerSec / 1024}KiB/s/{activeAtStart}x" : "unlimited")}) to client {clientId}");
					}
					finally
					{
						Interlocked.Decrement(ref _activeDownloads);
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[TcpFileTransfer] Handler error: {ex.Message}", false);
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
			DebugConsole.Log("[TcpFileTransfer] Server stopped");
		}
	}
}
