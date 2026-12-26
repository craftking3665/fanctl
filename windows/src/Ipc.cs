// Control channel: the named pipe \\.\pipe\fanctl (the original uses a Unix socket).
// One request per connection: client sends "command\n", server answers with a 4-byte
// length and UTF-8 text, client closes. Local only; no network access.

using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Fanctl
{
    public static class Client
    {
        /// Throws FanctlException if the service is not reachable.
        public static string Request(string pipe, string msg, int timeoutMs)
        {
            // Connect() would burn CPU until the timeout if there is no pipe at all.
            if (!Exists(pipe)) throw new FanctlException("der Dienst fanctl ist nicht erreichbar – läuft er?");
            using (NamedPipeClientStream s = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                try
                {
                    s.Connect(timeoutMs);
                    byte[] q = Encoding.UTF8.GetBytes(msg.Replace('\n', ' ') + "\n");
                    s.Write(q, 0, q.Length);
                    byte[] len = Fill(s, 4, timeoutMs);
                    int n = BitConverter.ToInt32(len, 0);
                    if (n < 0 || n > 1 << 20) throw new FanctlException("ungültige Antwort vom Dienst");
                    return Encoding.UTF8.GetString(Fill(s, n, timeoutMs));
                }
                catch (TimeoutException) { throw new FanctlException("der Dienst fanctl ist nicht erreichbar – läuft er?"); }
                catch (UnauthorizedAccessException) { throw new FanctlException("kein Zugriff auf den Dienst fanctl"); }
                catch (IOException e) { throw new FanctlException("keine Antwort vom Dienst fanctl: " + e.Message); }
            }
        }

        static byte[] Fill(Stream s, int n, int timeoutMs)
        {
            byte[] b = new byte[n];
            for (int got = 0; got < n; )
            {
                IAsyncResult r = s.BeginRead(b, got, n - got, null, null);
                if (!r.AsyncWaitHandle.WaitOne(timeoutMs)) throw new TimeoutException();
                int k = s.EndRead(r);
                if (k == 0) throw new IOException("Verbindung beendet");
                got += k;
            }
            return b;
        }

        public static bool Exists(string pipe)
        {
            // Not File.Exists: that would open the pipe and use up the connection.
            foreach (string p in Directory.GetFiles(@"\\.\pipe\", pipe)) if (Path.GetFileName(p) == pipe) return true;
            return false;
        }

        /// FANCTL_SOCKET, else the service, else a running dry run
        public static string Pipe()
        {
            string e = Environment.GetEnvironmentVariable("FANCTL_SOCKET");
            if (!string.IsNullOrEmpty(e)) return e;
            return !Exists(Paths.DefaultPipe) && Exists(Paths.DryPipe) ? Paths.DryPipe : Paths.DefaultPipe;
        }
    }

    public sealed class Server : IDisposable
    {
        const int MaxRequest = 512, PeerTimeout = 500;
        readonly NamedPipeServerStream s;
        IAsyncResult wait;

        /// group: who may send commands besides administrators. "INTERACTIVE" = whoever is
        /// signed in at this PC; null = administrators only.
        public Server(string name, string group)
        {
            PipeSecurity sec = new PipeSecurity();
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            using (WindowsIdentity me = WindowsIdentity.GetCurrent())
                sec.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            if (!string.IsNullOrEmpty(group))
            {
                IdentityReference id;
                try
                {
                    id = group.Equals("INTERACTIVE", StringComparison.OrdinalIgnoreCase) ? new SecurityIdentifier(WellKnownSidType.InteractiveSid, null)
                        : new NTAccount(group).Translate(typeof(SecurityIdentifier));
                    sec.AddAccessRule(new PipeAccessRule(id, PipeAccessRights.ReadWrite, AccessControlType.Allow));
                }
                catch (IdentityNotMappedException) { Log.Line("Warnung: unbekannte Gruppe '" + group + "' – nur Administratoren dürfen steuern"); }
            }
            try { s = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 65536, sec); }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                throw new FanctlException("Pipe " + name + ": " + e.Message + " (läuft fanctl schon?)");
            }
            Listen();
        }

        void Listen()
        {
            while (true)
            {
                try { wait = s.BeginWaitForConnection(null, null); return; }
                catch (IOException) { s.Disconnect(); } // client was gone before we got to it
            }
        }

        public WaitHandle Ready { get { return wait.AsyncWaitHandle; } }

        int Read(byte[] b, int off)
        {
            IAsyncResult r = s.BeginRead(b, off, b.Length - off, null, null);
            if (!r.AsyncWaitHandle.WaitOne(PeerTimeout)) throw new IOException("Zeitüberschreitung");
            return s.EndRead(r);
        }

        /// Serve the connected client, then wait for the next one. A client that hangs costs at most a second or so.
        public void Serve(Func<string, string> handle)
        {
            try
            {
                s.EndWaitForConnection(wait);
                byte[] b = new byte[MaxRequest];
                int n = 0, k;
                while (n < b.Length && (n == 0 || b[n - 1] != '\n') && (k = Read(b, n)) > 0) n += k;
                if (n > 0 && b[n - 1] == '\n')
                {
                    byte[] a = Encoding.UTF8.GetBytes(handle(Encoding.UTF8.GetString(b, 0, n).Trim()));
                    byte[] o = new byte[a.Length + 4];
                    BitConverter.GetBytes(a.Length).CopyTo(o, 0);
                    a.CopyTo(o, 4);
                    IAsyncResult w = s.BeginWrite(o, 0, o.Length, null, null);
                    if (w.AsyncWaitHandle.WaitOne(PeerTimeout))
                    {
                        s.EndWrite(w);
                        Read(b, 0); // returns once the client has read everything and closed
                    }
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            try { s.Disconnect(); }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            Listen();
        }

        public void Dispose() { s.Dispose(); }
    }
}
