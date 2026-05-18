using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using GladeAgenticAI.Services;
using GladeAgenticAI.Bridge;
using GladeAgenticAI.Core.Tools;

namespace GladeAgenticAI.Bridge
{
    /// <summary>
    /// HTTP server that exposes Unity tool execution and context gathering via REST API.
    /// Runs on localhost:8765 and processes requests on Unity main thread.
    /// </summary>
    [InitializeOnLoad]
    public static partial class UnityBridgeServer
    {
        private static HttpListener _listener;
        private static Thread _listenerThread;
        private static bool _isRunning = false;
        private static readonly Queue<HttpListenerContext> _requestQueue = new Queue<HttpListenerContext>();
        private static DateTime _lastRequestTime = DateTime.MinValue;
        private const int Port = 8765;
        private static readonly string BaseUrl = $"http://localhost:{Port}/";

        // Console watcher: main-thread-only event list + dedup tracking
        private static readonly List<ConsoleLogEvent> _pendingLogEvents = new List<ConsoleLogEvent>();
        private static readonly Dictionary<string, int> _logDedupCounts = new Dictionary<string, int>();
        private const int MaxPendingLogEvents = 50;

        private struct ConsoleLogEvent
        {
            public string message;
            public string stackTrace;
            public string logType;
            public double timestamp;
        }
        private const double ConnectionTimeoutSeconds = 10.0; // Consider disconnected if no request in 10 seconds
        private static int _compilationCount = 0;

        private static int _startRetryCount = 0;
        private static double _nextRetryTime = 0;
        private const double RetryDelaySeconds = 5.0;


        // Tool call tracking (exposed to GladeKitMCPWindow)
        private static int _toolCallCount = 0;
        private static string _lastToolCalled = null;

        /// <summary>Whether the bridge HTTP server is currently running.</summary>
        public static bool IsRunning => _isRunning;

        /// <summary>Whether a retry is pending (port busy, waiting for next attempt).</summary>
        public static bool IsWaitingToRetry => _nextRetryTime > 0;

        /// <summary>Check if port 8765 is held by our own Unity process.</summary>
        private static bool IsPortHeldBySelf()
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("powershell",
                    $"-Command \"Get-NetTCPConnection -LocalPort {Port} -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess\"")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    string pidStr = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit();
                    if (int.TryParse(pidStr, out int pid))
                        return pid == System.Diagnostics.Process.GetCurrentProcess().Id;
                }
            }
            catch { }
            return false;
        }

        /// <summary>Check if port 8765 is already bound by another socket.</summary>
        public static bool IsPortInUse()
        {
            try
            {
                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, Port);
                listener.Start();
                listener.Stop();
                return false;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>Reset retry counters and restart the server.</summary>
        public static void ForceRestart()
        {
            _startRetryCount = 0;
            _nextRetryTime = 0;
            StartServer();
        }


        /// <summary>Kill the process occupying port 8765, then start the server.</summary>
        public static void ForceReleasePort()
        {
            try
            {
                var output = new System.Text.StringBuilder();
                var psi = new System.Diagnostics.ProcessStartInfo("powershell",
                    $"-Command \"Get-NetTCPConnection -LocalPort {Port} -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess\"")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    output.Append(p.StandardOutput.ReadToEnd());
                    p.WaitForExit();
                }
                string pidStr = output.ToString().Trim();
                bool processWasAlive = false;
                if (int.TryParse(pidStr, out int pid) && pid > 0)
                {
                    // IMPORTANT: Never kill our own Unity process
                    int currentPid = System.Diagnostics.Process.GetCurrentProcess().Id;
                    if (pid == currentPid)
                    {
                        // Port held by our own process — close any stale persisted listener and retry immediately
                        Debug.LogWarning("[UnityBridge] Port " + Port + " held by self. Closing stale listener and restarting.");
                        var holders = Resources.FindObjectsOfTypeAll<BridgePersistence>();
                        foreach (var h in holders)
                        {
                            if (h != null && h.listener != null)
                            {
                                try { h.listener.Close(); } catch { }
                                h.listener = null;
                            }
                        }
                        _listener = null;
                        EditorApplication.delayCall += StartServer;
                    }
                    else
                    {
                        // Check if the process is still alive before trying to kill it
                        try
                        {
                            var aliveCheck = System.Diagnostics.Process.GetProcessById(pid);
                            if (!aliveCheck.HasExited)
                            {
                                processWasAlive = true;
                                var kill = new System.Diagnostics.ProcessStartInfo("powershell",
                                    $"-Command \"Stop-Process -Id {pid} -Force -ErrorAction SilentlyContinue\"")
                                {
                                    UseShellExecute = false,
                                    CreateNoWindow = true
                                };
                                using (var p = System.Diagnostics.Process.Start(kill))
                                    p.WaitForExit();
                                Debug.Log($"[UnityBridge] Killed process {pid} occupying port {Port}");
                            }
                        }
                        catch (System.ArgumentException)
                        {
                            // Process doesn't exist (orphaned TIME_WAIT port)
                        }
                    }
                }

                if (processWasAlive)
                {
                    // Process was alive and we killed it — short wait then restart
                    System.Threading.Thread.Sleep(500);
                    EditorApplication.delayCall += StartServer;
                }
                else
                {
                    // No process to kill (orphaned TIME_WAIT port or no listener).
                    // StartServer will keep retrying.
                    Debug.LogWarning("[UnityBridge] Port " + Port + " orphaned. StartServer will keep retrying every " + RetryDelaySeconds + "s.");
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[UnityBridge] ForceReleasePort failed: {e.Message}");
            }
        }

        /// <summary>Number of tool calls executed this session.</summary>
        public static int ToolCallCount => _toolCallCount;

        /// <summary>Name of the last tool that was called, or null if none.</summary>
        public static string LastToolCalled => _lastToolCalled;

        /// <summary>Recover the HttpListener saved by OnBeforeAssemblyReload, or null.</summary>
        private static HttpListener GetPersistentListener()
        {
            var holders = Resources.FindObjectsOfTypeAll<BridgePersistence>();
            if (holders != null && holders.Length > 0 && holders[0].listener != null)
                return holders[0].listener;
            return null;
        }

        /// <summary>Save HttpListener to a HideAndDontSave ScriptableObject so it survives domain reload.</summary>
        private static void SaveListenerToPersistence(HttpListener listener)
        {
            var holders = Resources.FindObjectsOfTypeAll<BridgePersistence>();
            var holder = (holders != null && holders.Length > 0) ? holders[0] : null;
            if (holder == null)
            {
                holder = ScriptableObject.CreateInstance<BridgePersistence>();
                holder.hideFlags = HideFlags.HideAndDontSave;
            }
            holder.listener = listener;
        }

        static UnityBridgeServer()
        {
            EditorApplication.update += ProcessRequests;
            CompilationPipeline.compilationFinished -= OnCompilationFinished;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
            Application.logMessageReceivedThreaded -= OnLogMessageReceived;
            Application.logMessageReceivedThreaded += OnLogMessageReceived;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.quitting -= OnEditorQuitting;
            EditorApplication.quitting += OnEditorQuitting;
            // Domain reload 后延迟重启 bridge（避免和编译/PlayMode 的端口操作冲突）
            EditorApplication.delayCall += () =>
            {
                if (!_isRunning && !IsPortInUse())
                    StartServer();
            };
        }

        private static void OnEditorQuitting()
        {
            if (_listener != null)
            {
                try { _listener.Close(); } catch { }
                _listener = null;
            }
            _isRunning = false;
        }

        private static void OnBeforeAssemblyReload()
        {
            if (_listener != null)
            {
                try { _listener.Close(); } catch { }
                _listener = null;
            }
            _isRunning = false;
            _startRetryCount = 0;
            _nextRetryTime = 0;
        }
        private static void OnLogMessageReceived(string condition, string stackTrace, LogType type)
        {
            // Only capture errors and exceptions
            if (type != LogType.Error && type != LogType.Exception) return;

            string dedupKey = condition; // Dedup by message text only — NOT stacktrace (line numbers change after recompile)
            string logTypeName = type.ToString();
            double ts = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;

            EditorApplication.delayCall += () =>
            {
                lock (_pendingLogEvents)
                {
                    if (_logDedupCounts.TryGetValue(dedupKey, out int count))
                    {
                        _logDedupCounts[dedupKey] = count + 1;
                        return; // Already queued; just increment count, don't add duplicate
                    }
                    _logDedupCounts[dedupKey] = 1;

                    if (_pendingLogEvents.Count >= MaxPendingLogEvents)
                        return; // Queue full — drop this event

                    _pendingLogEvents.Add(new ConsoleLogEvent
                    {
                        message = condition,
                        stackTrace = stackTrace,
                        logType = logTypeName,
                        timestamp = ts,
                    });
                }
            };
        }

        private static void OnCompilationFinished(object obj)
        {
            _compilationCount++;
            // 编译完成后延迟重启 bridge，避免 domain reload 期间端口冲突
            EditorApplication.delayCall += () =>
            {
                if (!_isRunning)
                    StartServer();
            };
        }

        /// <summary>
        /// Start the HTTP server on a background thread
        /// </summary>
        public static void StartServer()
        {
            if (_isRunning) return;

            if (_listener == null)
            {
                // Clean up any stale persisted listener from before domain reload
                var saved = GetPersistentListener();
                if (saved != null)
                {
                    try { saved.Close(); } catch { }
                    SaveListenerToPersistence(null);
                }

                try
                {
                    _listener = new HttpListener();
                    _listener.Prefixes.Add(BaseUrl);
                    _listener.Start();
                }
                catch (Exception e)
                {
                    _listener = null;
                    bool portBusy = e.Message.Contains("address") || e.Message.Contains("\u5957\u63a5\u5b57") || e.Message.Contains("Only one usage");
                    if (portBusy)
                    {
                        _startRetryCount++;
                        if (_startRetryCount == 1 && !IsPortHeldBySelf())
                        {
                            Debug.LogWarning("[UnityBridge] Auto-releasing port " + Port + "...");
                            ForceReleasePort();
                            return;
                        }
                        Debug.LogWarning("[UnityBridge] Port " + Port + " busy, retry " + _startRetryCount + " in " + RetryDelaySeconds + "s...");
                        _nextRetryTime = EditorApplication.timeSinceStartup + RetryDelaySeconds;
                    }
                    else
                    {
                        _startRetryCount = 0;
                        Debug.LogError("[UnityBridge] Failed to start server: " + e.Message);
                    }
                    return;
                }
            }

            _isRunning = true;
            _startRetryCount = 0;
            _nextRetryTime = 0;

            // Ensure the background thread is alive
            if (_listenerThread == null || !_listenerThread.IsAlive)
            {
                _listenerThread = new Thread(ListenForRequests)
                {
                    IsBackground = true,
                    Name = "UnityBridgeServer"
                };
                _listenerThread.Start();
            }

            Debug.Log("[UnityBridge] \u2705 Server started on " + BaseUrl);
        }
        public static void StopServer(bool fullCleanup = false)
        {
            _nextRetryTime = 0;
            _startRetryCount = 0;

            if (_isRunning)
            {
                _isRunning = false;
                Debug.Log("[UnityBridge] Server paused \u2014 HttpListener kept alive for instant restart");
            }
        }
        private static void ListenForRequests()
        {
            while (_isRunning && _listener != null && _listener.IsListening)
            {
                try
                {
                    var context = _listener.GetContext();
                    lock (_requestQueue)
                    {
                        _requestQueue.Enqueue(context);
                    }
                }
                catch (HttpListenerException)
                {
                    // Server stopped
                    break;
                }
                catch (System.Threading.ThreadAbortException)
                {
                    // Unity domain reload - expected, exit quietly
                    // ThreadAbortException automatically re-throws, but we're breaking anyway
                    break;
                }
                catch (Exception e)
                {
                    // Check if this is a thread abort (Unity domain reload)
                    // ThreadAbortException message often contains "Thread was being aborted"
                    if (e is System.Threading.ThreadAbortException || 
                        e.Message.Contains("Thread was being aborted", System.StringComparison.OrdinalIgnoreCase))
                    {
                        // Unity domain reload - expected, exit quietly
                        break;
                    }
                    
                    // Only log other errors if not shutting down
                    if (_isRunning)
                    {
                        Debug.LogError($"[UnityBridge] Error accepting request: {e.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// Process queued requests on Unity main thread (called via EditorApplication.update).
        /// Processes ONE request per frame to prevent a slow tool call from blocking all others.
        /// </summary>
        private static bool _isProcessingRequest = false;

        private static void ProcessRequests()
        {
            if (_isProcessingRequest)
                return;

            // Timed retry for port-busy failures
            if (!_isRunning && _nextRetryTime > 0 && EditorApplication.timeSinceStartup >= _nextRetryTime)
            {
                _nextRetryTime = 0;
                StartServer();
                return;
            }

            // During soft stop, drain the queue without processing
            if (!_isRunning)
            {
                lock (_requestQueue)
                {
                    _requestQueue.Clear();
                }
                return;
            }

            HttpListenerContext context = null;
            lock (_requestQueue)
            {
                if (_requestQueue.Count > 0)
                    context = _requestQueue.Dequeue();
            }

            if (context != null)
            {
                _isProcessingRequest = true;
                try
                {
                    HandleRequest(context);
                }
                finally
                {
                    _isProcessingRequest = false;
                }
            }
        }


        /// <summary>UTC time of the last request received by the bridge, or DateTime.MinValue if none.</summary>
        public static DateTime LastRequestTime => _lastRequestTime;

        /// <summary>
        /// Check if a client is currently connected (has made a request recently)
        /// </summary>
        public static bool IsConnected()
        {
            if (!_isRunning)
                return false;
            
            if (_lastRequestTime == DateTime.MinValue)
                return false; // Never received a request
            
            double secondsSinceLastRequest = (DateTime.Now - _lastRequestTime).TotalSeconds;
            return secondsSinceLastRequest < ConnectionTimeoutSeconds;
        }

        /// <summary>
        /// Menu item: Open the GladeKit MCP status window.
        /// Kept for backwards compatibility — redirects to the new EditorWindow.
        /// </summary>
        [MenuItem("Window/GladeKit/Check Status")]
        public static void CheckServerStatus()
        {
            GladeKitMCPWindow.ShowWindow();
        }
    }
}