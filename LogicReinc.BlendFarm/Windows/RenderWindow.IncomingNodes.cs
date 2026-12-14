using Avalonia.Threading;
using LogicReinc.BlendFarm.Client;
using LogicReinc.BlendFarm.Objects;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Windows
{
    // Nodes in "connect out" mode dial this PC, so they need no firewall rule or admin rights.
    // They're added to the node list and connected as soon as they arrive.
    public partial class RenderWindow
    {
        private Action<string, string, bool> _incomingNodeHandler;

        private void InitializeIncomingNodes()
        {
            if (Manager == null || !BlendFarmSettings.Instance.AcceptIncomingNodes)
                return;

            int port = BlendFarmSettings.Instance.IncomingNodePort;
            try
            {
                IncomingNodes.Start(port);
            }
            catch (Exception ex)
            {
                AddActivityLog($"Can't accept nodes that connect in on port {port}: {ex.Message}", ActivityLogType.Warning);
                return;
            }

            _incomingNodeHandler = (name, ip, pickedUp) => Dispatcher.UIThread.Post(() => HandleIncomingNode(name, ip, pickedUp));
            IncomingNodes.OnNodeArrived += _incomingNodeHandler;
            Closed += (_, __) =>
            {
                IncomingNodes.OnNodeArrived -= _incomingNodeHandler;
                IncomingNodes.Stop();
            };

            string[] addresses = IncomingNodes.LocalAddresses();
            string where = addresses.Length == 0 ? "this PC's IP address" : string.Join(" or ", addresses);
            AddActivityLog($"Render nodes without admin rights can connect to this PC: on the node, run \"Connect to main PC.bat\" and enter {where}");

            //Arrived before this window subscribed
            foreach (string parked in IncomingNodes.ParkedNames())
                HandleIncomingNode(parked, null, false);
        }

        private void HandleIncomingNode(string name, string ip, bool pickedUp)
        {
            if (Manager == null)
                return;
            RenderNode node;
            try
            {
                node = Manager.TryAddIncomingNode(name);
            }
            catch (Exception ex)
            {
                AddActivityLog($"Couldn't add node {name}: {ex.Message}", ActivityLogType.Error);
                return;
            }

            //Remember it, so it's listed (and waited for) after a restart
            BlendFarmSettings settings = BlendFarmSettings.Instance;
            if (!settings.PastClients.ContainsKey(node.Name))
            {
                settings.PastClients[node.Name] = new BlendFarmSettings.HistoryClient()
                {
                    Name = node.Name,
                    Address = node.Address,
                    RenderType = node.RenderType
                };
                settings.TrySave();
            }

            AddActivityLog($"{node.NodeTitle} connected in{(ip != null ? $" from {ip}" : "")}", ActivityLogType.Success);

            //A Connect() that was waiting for this node already has the connection
            if (pickedUp)
                return;
            //The user disconnected it on purpose: keep the connection parked until they click Connect
            if (node.IsManuallyDisconnected)
                return;
            //It only dials again after losing the previous connection, so the old one is dead
            if (node.Connected)
                node.DropStaleConnection();

            _ = ConnectIncomingNode(node);
        }

        private async Task ConnectIncomingNode(RenderNode node)
        {
            try
            {
                if (!node.Connected)
                    await node.ConnectAndPrepare(Version.Name);
                else if (!node.IsPrepared)
                    await node.PrepareVersion(Version.Name);

                OpenBlenderProject project = CurrentProject;
                if (node.Connected && node.IsEnabled && project != null && !node.IsSessionSynced(project.SessionID))
                    await SyncManagedNodes(project, new[] { node });
            }
            catch (Exception ex)
            {
                node.UpdateException(NodeConnectionPolicy.DescribeFailure(ex, node.Address));
            }
        }
    }
}
