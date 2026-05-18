using System.Net;
using UnityEngine;

namespace GladeAgenticAI.Bridge
{
    /// <summary>
    /// Persists HttpListener across domain reload via HideAndDontSave.
    /// OnBeforeAssemblyReload saves the listener here; StartServer recovers it after reload,
    /// avoiding HTTP.SYS URL re-registration entirely.
    /// </summary>
    internal class BridgePersistence : ScriptableObject
    {
        public HttpListener listener;
    }
}
