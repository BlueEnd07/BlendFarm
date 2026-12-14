using LogicReinc.BlendFarm.Windows;
using System;

namespace LogicReinc.BlendFarm.Agent
{
    /// <summary>
    /// Runs the MCP endpoint for AI agents inside the app and tracks which window the tools act on.
    /// </summary>
    public static class AgentHost
    {
        /// <summary>The main window, once a project is open</summary>
        public static RenderWindow Main { get; set; }
        /// <summary>The start screen, while it is shown</summary>
        public static ProjectWindow Launcher { get; set; }

        public static McpHttpServer Server { get; private set; }
        /// <summary>Why the endpoint isn't running (port in use, ...), or null</summary>
        public static string StartError { get; private set; }

        public static void Start()
        {
            BlendFarmSettings settings = BlendFarmSettings.Instance;
            if (!settings.AgentApiEnabled || Server != null)
                return;
            int port = settings.AgentApiPort > 0 && settings.AgentApiPort < 65536 ? settings.AgentApiPort : BlendFarmSettings.DefaultAgentApiPort;
            McpProtocol protocol = new McpProtocol(new AgentTools.LiveHost(), typeof(AgentHost).Assembly.GetName().Version?.ToString(), AgentTools.Instructions);
            McpHttpServer server = new McpHttpServer(protocol, port);
            try
            {
                server.Start();
                Server = server;
                StartError = null;
                Console.WriteLine($"Agent access (MCP) at {server.Endpoint}");
            }
            catch (Exception ex)
            {
                server.Dispose();
                StartError = $"Agent access (MCP) couldn't use port {port}: {ex.Message}";
                Console.WriteLine(StartError);
            }
        }

        public static void Stop()
        {
            Server?.Dispose();
            Server = null;
        }
    }
}
