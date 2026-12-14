using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Shared.Communication
{
    /// <summary>
    /// "Connect out" mode: a render node dials the main PC instead of waiting for it.
    /// Outgoing connections need no Windows Firewall rule, so such a node needs no admin rights.
    ///
    /// Right after connecting, the node sends one line identifying itself; after that the connection
    /// carries the normal protocol, with the main PC as the requesting side exactly as if it had dialed.
    /// </summary>
    public static class IncomingNodeHandshake
    {
        /// <summary>TCP port the main PC listens on for nodes that connect out</summary>
        public const int DefaultPort = 15001;

        private const string Prefix = "BLENDFARM-NODE|1|";
        private const int MaxLineBytes = 512;

        public static byte[] Build(string nodeName)
            => Encoding.UTF8.GetBytes(Prefix + Sanitize(nodeName) + "\n");

        /// <summary>Node names travel in one line and end up in addresses and settings keys</summary>
        public static string Sanitize(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "Node";
            StringBuilder sb = new StringBuilder();
            foreach (char c in name.Trim())
                if (!char.IsControl(c) && c != '|' && c != ':')
                    sb.Append(c);
            string result = sb.ToString().Trim();
            if (result.Length > 64)
                result = result.Substring(0, 64);
            return result.Length == 0 ? "Node" : result;
        }

        public static bool TryParse(string line, out string nodeName)
        {
            nodeName = null;
            if (line == null || !line.StartsWith(Prefix, StringComparison.Ordinal))
                return false;
            nodeName = Sanitize(line.Substring(Prefix.Length));
            return true;
        }

        /// <summary>
        /// Reads the handshake line byte by byte, so nothing after it is consumed from the stream
        /// </summary>
        public static async Task<string> ReadLineAsync(Stream stream, CancellationToken token)
        {
            byte[] one = new byte[1];
            using (MemoryStream line = new MemoryStream())
            {
                while (line.Length < MaxLineBytes)
                {
                    int read = await stream.ReadAsync(one, 0, 1, token);
                    if (read == 0)
                        throw new IOException("Connection closed during handshake");
                    if (one[0] == (byte)'\n')
                        return Encoding.UTF8.GetString(line.ToArray());
                    line.WriteByte(one[0]);
                }
            }
            throw new InvalidDataException("Handshake line too long");
        }
    }
}
