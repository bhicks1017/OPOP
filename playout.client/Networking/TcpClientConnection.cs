using System;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace OPOP.Client.Networking
{
    /// <summary>
    /// Handles the Client-side TCP connection to OPOP Server.
    /// Sends commands & receives status updates.
    /// </summary>
    public class TcpClientConnection
    {
        private TcpClient? client;
        private NetworkStream? stream;

        private Thread? receiveThread;
        private bool running = false;

        public event Action<string>? OnStatusReceived;
        public event Action<string>? OnLog;
        public event Action<System.Collections.Generic.List<LiveInputDTO>>? LiveInputsReceived;

        /// <summary>
        /// Connects to server (e.g. localhost:5000).
        /// </summary>
        public bool Connect(string host, int port)
        {
            try
            {
                client = new TcpClient();
                client.Connect(host, port);

                stream = client.GetStream();
                running = true;

                OnLog?.Invoke($"Connected to server {host}:{port}");

                receiveThread = new Thread(ReceiveLoop);
                receiveThread.IsBackground = true;
                receiveThread.Start();

                return true;
            }
            catch (Exception ex)
            {
                OnLog?.Invoke($"Connection error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Sends a command to the server (PLAY, STOP, LIVE, etc.).
        /// </summary>
        public void SendCommand(string cmd)
        {
            if (stream == null || !client!.Connected)
            {
                OnLog?.Invoke("Cannot send command, not connected.");
                return;
            }

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(cmd + "\n");
                stream.Write(bytes, 0, bytes.Length);
                OnLog?.Invoke("CMD OUT: " + cmd);
            }
            catch (Exception ex)
            {
                OnLog?.Invoke("Send error: " + ex.Message);
            }
        }

        /// <summary>
        /// Loop listening for server status messages.
        /// </summary>
        private void ReceiveLoop()
        {
            var buffer = new byte[2048];

            while (running)
            {
                try
                {
                    int bytesRead = stream!.Read(buffer, 0, buffer.Length);
                    if (bytesRead <= 0)
                        break;

                    string msg = Encoding.UTF8.GetString(buffer, 0, bytesRead).Trim();

                    if (msg.StartsWith("LIVE_INPUTS|"))
                    {
                        string json = msg.Substring("LIVE_INPUTS|".Length);
                        var list = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<LiveInputDTO>>(json);
                        if (list != null)
                        {
                            LiveInputsReceived?.Invoke(list);
                        }
                    }

                    OnStatusReceived?.Invoke(msg);
                    OnLog?.Invoke("STATUS IN: " + msg);
                }
                catch
                {
                    Thread.Sleep(50);
                }
            }

            OnLog?.Invoke("Disconnected from server.");
        }

        /// <summary>
        /// Disconnect the client.
        /// </summary>
        public void Disconnect()
        {
            running = false;

            try
            {
                client?.Close();
                OnLog?.Invoke("Disconnected.");
            }
            catch { }
        }
    }

    public class LiveInputDTO
    {
        public string Name { get; set; } = string.Empty;
        public string SourceType { get; set; } = string.Empty;
        public string SourceLocation { get; set; } = string.Empty;
    }
}