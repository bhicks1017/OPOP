using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OPOP.Core.IPC
{
    // Very small helper for demo: server accepts a single client connection and processes line-delimited JSON commands.
    public class NamedPipeIpcServer : IDisposable
    {
        private static readonly string IpcServerLogPath = Path.Combine(Path.GetTempPath(), "opop-ipc-server.log");
        private readonly string _pipeName;
        private bool _running;
        private NamedPipeServerStream? _server;

        public Func<IpcCommand, Task<IpcResponse>>? OnCommandAsync { get; set; }
        public event Action<bool>? ClientConnectionChanged;

        public NamedPipeIpcServer(string pipeName)
        {
            _pipeName = pipeName;
        }

        private static void LogServer(string message)
        {
            try
            {
                File.AppendAllText(IpcServerLogPath, $"{DateTime.UtcNow:O} {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }

        public async Task StartAsync()
        {
            _running = true;
            LogServer($"StartAsync begin. pipe={_pipeName}");
            while (_running)
            {
                NamedPipeServerStream? acceptor = null;
                try
                {
                    acceptor = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    _server = acceptor;
                    LogServer($"Waiting for connection. pipe={_pipeName}");
                    await acceptor.WaitForConnectionAsync().ConfigureAwait(false);
                    LogServer($"Client connected. pipe={_pipeName}");
                    ClientConnectionChanged?.Invoke(true);

                    var connectedClient = acceptor;
                    _ = Task.Run(() => HandleClientAsync(connectedClient));
                    acceptor = null;
                    _server = null;
                }
                catch (Exception ex)
                {
                    LogServer($"Accept loop error. pipe={_pipeName}. {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    try { acceptor?.Dispose(); } catch { }
                }
            }

            LogServer($"StartAsync end. pipe={_pipeName}");
        }

        private async Task HandleClientAsync(NamedPipeServerStream server)
        {
            try
            {
                LogServer($"HandleClientAsync begin. pipe={_pipeName}");
                using var reader = new StreamReader(server, new UTF8Encoding(false));
                using var writer = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = true };

                while (_running && server.IsConnected)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null)
                        break;

                    IpcResponse response;
                    try
                    {
                        var cmd = JsonSerializer.Deserialize<IpcCommand>(line);
                        if (cmd == null)
                        {
                            response = new IpcResponse(false, "Invalid command payload");
                        }
                        else if (cmd.Type == IpcCommandType.Ping)
                        {
                            response = new IpcResponse(true, "Pong");
                        }
                        else if (OnCommandAsync == null)
                        {
                            response = new IpcResponse(false, "IPC handler not configured");
                        }
                        else
                        {
                            response = await OnCommandAsync(cmd).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        response = new IpcResponse(false, $"IPC command error: {ex.Message}");
                    }

                    var outJson = JsonSerializer.Serialize(response);
                    await writer.WriteLineAsync(outJson).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                LogServer($"Client session error. pipe={_pipeName}. {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                LogServer($"HandleClientAsync end. pipe={_pipeName}");
                ClientConnectionChanged?.Invoke(false);
                try { server.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _server?.Dispose(); } catch { }
        }
    }

    public class NamedPipeIpcClient : IDisposable
    {
        private static readonly string IpcClientLogPath = Path.Combine(Path.GetTempPath(), "opop-ipc-client.log");
        private readonly string _pipeName;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private NamedPipeClientStream? _client;
        private StreamReader? _reader;
        private StreamWriter? _writer;
        private bool _persistentConnected = false;

        public event Action<bool>? ConnectionStatusChanged; // true = connected, false = disconnected

        public NamedPipeIpcClient(string pipeName)
        {
            _pipeName = pipeName;
        }

        private static void LogClient(string message)
        {
            try
            {
                File.AppendAllText(IpcClientLogPath, $"{DateTime.UtcNow:O} {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }

        public bool IsConnected => _persistentConnected && _client is { IsConnected: true };

        /// <summary>
        /// Establishes a persistent connection to the server.
        /// </summary>
        public async Task ConnectAsync(int timeoutMs = 3000)
        {
            bool notifyConnected = false;
            bool notifyDisconnected = false;

            await _sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (IsConnected)
                    return;

                DisconnectInternal();

                Exception? lastError = null;
                const int maxAttempts = 5;
                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    try
                    {
                        LogClient($"Connect attempt {attempt}/{maxAttempts}. pipe={_pipeName}. timeoutMs={timeoutMs}");
                        _client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                        await _client.ConnectAsync(timeoutMs).ConfigureAwait(false);
                        _reader = new StreamReader(_client, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
                        _writer = new StreamWriter(_client, new UTF8Encoding(false), bufferSize: 8192, leaveOpen: true) { AutoFlush = true };
                        _persistentConnected = true;
                        notifyConnected = true;
                        lastError = null;
                        LogClient($"Connect success. pipe={_pipeName}");
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        LogClient($"Connect attempt failed. pipe={_pipeName}. {ex.GetType().Name}: {ex.Message}");
                        DisconnectInternal();
                        if (attempt < maxAttempts)
                        {
                            await Task.Delay(250).ConfigureAwait(false);
                        }
                    }
                }

                if (lastError != null)
                {
                    notifyDisconnected = true;
                    throw lastError;
                }
            }
            catch (Exception ex)
            {
                LogClient($"ConnectAsync failed. pipe={_pipeName}. {ex.GetType().Name}: {ex.Message}");
                DisconnectInternal();
                notifyDisconnected = true;
                throw;
            }
            finally
            {
                _sendLock.Release();
            }

            if (notifyConnected)
                ConnectionStatusChanged?.Invoke(true);
            else if (notifyDisconnected)
                ConnectionStatusChanged?.Invoke(false);
        }

        /// <summary>
        /// Sends a command to the server using the persistent connection.
        /// If disconnected, attempts to reconnect first.
        /// </summary>
        public async Task<IpcResponse?> SendAsync(IpcCommand cmd, int timeoutMs = 3000)
        {
            if (!IsConnected)
            {
                try
                {
                    await ConnectAsync(timeoutMs).ConfigureAwait(false);
                }
                catch
                {
                    return null;
                }
            }

            bool notifyDisconnected = false;
            IpcResponse? response = null;

            await _sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsConnected || _writer == null || _reader == null)
                    return null;

                var json = JsonSerializer.Serialize(cmd);
                await _writer.WriteLineAsync(json).ConfigureAwait(false);

                var effectiveTimeoutMs = timeoutMs > 0 ? timeoutMs : 3000;
                var readTask = _reader.ReadLineAsync();
                var completedTask = await Task.WhenAny(readTask, Task.Delay(effectiveTimeoutMs)).ConfigureAwait(false);

                if (completedTask != readTask)
                {
                    LogClient($"Send timeout. pipe={_pipeName}. cmd={cmd.Type}. timeoutMs={effectiveTimeoutMs}");
                    DisconnectInternal();
                    notifyDisconnected = true;
                }
                else
                {
                    var respLine = await readTask.ConfigureAwait(false);
                    if (respLine == null)
                    {
                        LogClient($"Send disconnected before response. pipe={_pipeName}. cmd={cmd.Type}");
                        DisconnectInternal();
                        notifyDisconnected = true;
                    }
                    else
                    {
                        response = JsonSerializer.Deserialize<IpcResponse>(respLine);
                        if (response == null)
                            LogClient($"Send got unparsable response. pipe={_pipeName}. cmd={cmd.Type}");
                    }
                }
            }
            catch (Exception ex)
            {
                LogClient($"SendAsync exception. pipe={_pipeName}. cmd={cmd.Type}. {ex.GetType().Name}: {ex.Message}");
                DisconnectInternal();
                notifyDisconnected = true;
            }
            finally
            {
                _sendLock.Release();
            }

            if (notifyDisconnected)
                ConnectionStatusChanged?.Invoke(false);

            return response;
        }

        public void Disconnect()
        {
            _sendLock.Wait();
            try
            {
                DisconnectInternal();
            }
            finally
            {
                _sendLock.Release();
            }

            ConnectionStatusChanged?.Invoke(false);
        }

        private void DisconnectInternal()
        {
            _persistentConnected = false;

            try { _writer?.Dispose(); } catch { }
            try { _reader?.Dispose(); } catch { }
            try { _client?.Dispose(); } catch { }

            _writer = null;
            _reader = null;
            _client = null;
        }

        public void Dispose()
        {
            Disconnect();
            _sendLock.Dispose();
        }
    }
}
