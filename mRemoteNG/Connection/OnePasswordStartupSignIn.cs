using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using System.Windows.Forms;
using ExternalConnectors.OP;
using mRemoteNG.App;
using mRemoteNG.Messages;
using mRemoteNG.Resources.Language;
using mRemoteNG.Tree;

namespace mRemoteNG.Connection
{
    /// <summary>
    /// Signs in to 1Password once, when the connections are loaded, and reads every 1Password item the
    /// connections refer to into memory. Connecting later uses those credentials without another prompt.
    /// Nothing happens when no connection uses 1Password.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class OnePasswordStartupSignIn
    {
        public static void Start(ConnectionTreeModel connectionTree, Control uiThread)
        {
            List<string> references = CollectReferences(connectionTree);
            if (references.Count == 0)
                return;

            Task.Run(() =>
            {
                IReadOnlyList<OnePasswordCliException> errors;
                try
                {
                    errors = OnePasswordCli.SignInAndPreload(references);
                }
                catch (Exception ex)
                {
                    errors = [new OnePasswordCliException(ex.Message, string.Empty)];
                }

                Report(uiThread, references.Count, errors);
            });
        }

        public static List<string> CollectReferences(ConnectionTreeModel connectionTree)
        {
            List<string> references = new();
            if (connectionTree == null)
                return references;

            foreach (ConnectionInfo connection in connectionTree.GetRecursiveChildList())
            {
                if (connection.ExternalCredentialProvider == ExternalCredentialProvider.OnePassword &&
                    !string.IsNullOrWhiteSpace(connection.UserViaAPI))
                    references.Add(connection.UserViaAPI);

                if (connection.RDGatewayExternalCredentialProvider == ExternalCredentialProvider.OnePassword &&
                    !string.IsNullOrWhiteSpace(connection.RDGatewayUserViaAPI))
                    references.Add(connection.RDGatewayUserViaAPI);
            }

            return references.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void Report(Control uiThread, int referenceCount, IReadOnlyList<OnePasswordCliException> errors)
        {
            void AddMessages()
            {
                if (errors.Count == 0)
                {
                    Runtime.MessageCollector.AddMessage(MessageClass.InformationMsg,
                        string.Format(Language.ECPOnePasswordPreloaded, referenceCount));
                    return;
                }

                foreach (OnePasswordCliException error in errors)
                {
                    if (!string.IsNullOrEmpty(error.Arguments))
                        Runtime.MessageCollector.AddMessage(MessageClass.InformationMsg, Language.ECPOnePasswordCommandLine + ": " + error.Arguments, true);
                    Runtime.MessageCollector.AddMessage(MessageClass.WarningMsg, Language.ECPOnePasswordReadFailed + Environment.NewLine + error.Message);
                }
            }

            if (uiThread is { IsDisposed: false, IsHandleCreated: true })
                uiThread.BeginInvoke((Action)AddMessages);
        }
    }
}
