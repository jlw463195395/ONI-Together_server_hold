using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Networking.Components;
using Shared.Profiling;

namespace ONI_Together.Networking.Transfer
{
	public static class TcpFileTransferClient
	{
		private const int MaxFileNameBytes = 1024;
		private const int MaxFileBytes = 256 * 1024 * 1024;
		/// <summary>Fast connect timeout (3.0s) so NAT/firewall-blocked TCP ports fall back to UDP immediately.</summary>
		public const int ConnectTimeoutMs = 3000;
		/// <summary>Tight header read timeout (5.0s) so mismatched/silent services on the port fail fast to UDP fallback.</summary>
		public const int HeaderReadTimeoutMs = 5000;

		public static void Download(string hostIp, int tcpPort, ulong clientId, string token, System.Action<string, byte[]> onComplete, System.Action<string> onError)
		{
			using var _ = Profiler.Scope();

			int timeoutSeconds = Math.Max(5, Configuration.Instance?.Client?.TimeoutSeconds ?? 30);
			Thread thread = new Thread(() => DownloadThread(hostIp, tcpPort, clientId, token, timeoutSeconds, onComplete, onError))
			{
				IsBackground = true,
				Name = "TcpFileTransfer_Download"
			};
			thread.Start();
		}

		private static void DownloadThread(string hostIp, int tcpPort, ulong clientId, string token, int timeoutSeconds, System.Action<string, byte[]> onComplete, System.Action<string> onError)
		{
			using var _ = Profiler.Scope();

			try
			{
				TcpClient client = IPAddress.TryParse(hostIp, out var literalAddr)
					? new TcpClient(literalAddr.AddressFamily)
					: new TcpClient();
				using (client)
				{
					client.ReceiveBufferSize = 65536;
					IAsyncResult ar = client.BeginConnect(hostIp, tcpPort, null, null);
					using (ar.AsyncWaitHandle)
					{
						if (!ar.AsyncWaitHandle.WaitOne(ConnectTimeoutMs))
						{
							try { client.Close(); } catch { }
							throw new TimeoutException($"TCP connection to {hostIp}:{tcpPort} timed out after {ConnectTimeoutMs}ms");
						}
					}
					client.EndConnect(ar);

					NetworkStream stream = client.GetStream();
					stream.ReadTimeout = HeaderReadTimeoutMs;
					stream.WriteTimeout = HeaderReadTimeoutMs;

					byte[] idBytes = BitConverter.GetBytes(clientId);
					stream.Write(idBytes, 0, 8);

					byte[] tokenBytes = Encoding.UTF8.GetBytes(token ?? string.Empty);
					stream.Write(BitConverter.GetBytes(tokenBytes.Length), 0, 4);
					stream.Write(tokenBytes, 0, tokenBytes.Length);
					stream.Flush();

					byte[] fileNameLenBuf = ReadExact(stream, 4);
					int fileNameLen = BitConverter.ToInt32(fileNameLenBuf, 0);
					if (fileNameLen <= 0 || fileNameLen > MaxFileNameBytes)
						throw new IOException($"Invalid TCP transfer filename length: {fileNameLen}");
					byte[] fileNameBuf = ReadExact(stream, fileNameLen);
					string fileName = Encoding.UTF8.GetString(fileNameBuf);

					byte[] fileSizeBuf = ReadExact(stream, 4);
					int fileSize = BitConverter.ToInt32(fileSizeBuf, 0);
					if (fileSize <= 0 || fileSize > MaxFileBytes)
						throw new IOException($"Invalid TCP transfer file size: {fileSize}");

					// Valid header received — raise read timeout for full (possibly paced) save payload transfer.
					stream.ReadTimeout = timeoutSeconds * 1000;
					stream.WriteTimeout = timeoutSeconds * 1000;

					DebugConsole.Log($"[TcpFileTransfer] Downloading '{fileName}' ({fileSize} bytes)");

					byte[] data = new byte[fileSize];
					int received = 0;

					var stopwatch = System.Diagnostics.Stopwatch.StartNew();
					long lastBytes = 0;
					double lastUpdate = 0;

                    while (received < fileSize)
                    {
                        int toRead = Math.Min(65536, fileSize - received);
                        int n = stream.Read(data, received, toRead);
                        if (n == 0) throw new IOException("Connection closed during transfer");
                        received += n;

                        double elapsed = stopwatch.Elapsed.TotalSeconds;
                        if (elapsed - lastUpdate >= 0.5 || received == fileSize) // update every 0.5s or at end
                        {
                            double deltaTime = elapsed - lastUpdate;
                            long bytesDelta = received - lastBytes;
                            double speed = deltaTime > 0 ? bytesDelta / deltaTime : 0;
                            double timeRemaining = speed > 0 ? (fileSize - received) / speed : 0;

                            lastBytes = received;
                            lastUpdate = elapsed;

                            int percent = (int)((double)received * 100 / fileSize);
                            MainThreadExecutor.dispatcher?.QueueEvent(() =>
                            {
                                var bar = CreateClientProgressBar(percent);
                                string message = string.Format(
                                    STRINGS.UI.MP_OVERLAY.CLIENT.TCP_DOWNLOADING_SAVE_FILE,
                                    bar,
                                    percent,
                                    FormatTime(timeRemaining)
                                );
                                MultiplayerOverlay.ShowTransferStatus(message);
                            });
                        }
                    }

                    stopwatch.Stop();

                    DebugConsole.Log($"[TcpFileTransfer] Download complete: '{fileName}' ({received} bytes)");

					MainThreadExecutor.dispatcher?.QueueEvent(() =>
					{
						onComplete(fileName, data);
					});
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[TcpFileTransfer] Download failed: {ex.Message}", false);
				MainThreadExecutor.dispatcher?.QueueEvent(() =>
				{
					onError(ex.Message);
				});
			}
		}

		private static byte[] ReadExact(NetworkStream stream, int count)
		{
			using var _ = Profiler.Scope();

			byte[] buf = new byte[count];
			int read = 0;
			while (read < count)
			{
				int n = stream.Read(buf, read, count - read);
				if (n == 0)
					throw new IOException("Connection closed while reading");
				read += n;
			}
			return buf;
		}

        private static string CreateClientProgressBar(int percent)
        {
	        using var _ = Profiler.Scope();

            int barLength = 30;  // Larger bar for the client
            int filled = (percent * barLength) / 100;
            string bar = "";

            for (int i = 0; i < barLength; i++)
            {
                if (i < filled)
                    bar += STRINGS.UI.MP_OVERLAY.SYNC.PROGRESS_BAR_FILLED;  // Filled
                else
                    bar += STRINGS.UI.MP_OVERLAY.SYNC.PROGRESS_BAR_EMPTY;  // Empty
            }

            return string.Format(STRINGS.UI.MP_OVERLAY.SYNC.PROGRESS_BAR, bar);
        }

        private static string FormatTime(double seconds)
        {
	        using var _ = Profiler.Scope();

            if (double.IsInfinity(seconds) || seconds < 0)
                return "--";

			int roundedSeconds = (int)Math.Ceiling(seconds);
            TimeSpan t = TimeSpan.FromSeconds(roundedSeconds);

			//if (seconds < 1)
			//	return $"{seconds:0.00}s"; // milliseconds (replaced by rounding up to the next second)


            if (t.TotalHours >= 1)
                return $"{(int)t.TotalHours}h {t.Minutes}m";
            if (t.TotalMinutes >= 1)
                return $"{t.Minutes}m {t.Seconds}s";

            return $"{t.Seconds}s";
        }
    }
}
