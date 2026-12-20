using System.Linq;
using ExternalConnectors.OP;
using mRemoteNG.Connection;
using mRemoteNG.Container;
using mRemoteNG.Tree;
using mRemoteNG.Tree.Root;
using NUnit.Framework;

namespace mRemoteNGTests.Connection
{
    public class OnePasswordTests
    {
        [TestCase("op://Private/My Server", null, "Private", "My Server")]
        [TestCase("op://Private/My%20Server", null, "Private", "My Server")]
        [TestCase("op:///abc123", null, null, "abc123")]
        [TestCase("op://Work/Jump Host?account=knowit.1password.eu", "knowit.1password.eu", "Work", "Jump Host")]
        [TestCase("op://Work/Jump Host/password", null, "Work", "Jump Host")]
        [TestCase("  OP://Work/Server  ", null, "Work", "Server")]
        public void ParsesReferences(string input, string account, string vault, string item)
        {
            OnePasswordReference reference = OnePasswordReference.Parse(input);
            Assert.That(reference.Account, Is.EqualTo(account));
            Assert.That(reference.Vault, Is.EqualTo(vault));
            Assert.That(reference.Item, Is.EqualTo(item));
        }

        [TestCase("")]
        [TestCase("Private/Server")]
        [TestCase("op://Private")]
        [TestCase("op://Private/")]
        public void RejectsInvalidReferences(string input)
        {
            Assert.Throws<OnePasswordCliException>(() => OnePasswordReference.Parse(input));
        }

        [Test]
        public void CacheKeyIgnoresCase()
        {
            Assert.That(OnePasswordReference.Parse("op://Private/Server").CacheKey,
                Is.EqualTo(OnePasswordReference.Parse("op://private/SERVER").CacheKey));
        }

        [Test]
        public void CollectsConnectionAndGatewayReferencesOnce()
        {
            RootNodeInfo root = new(RootNodeType.Connection);
            ContainerInfo folder = new();
            root.AddChild(folder);
            folder.AddChild(Connection(c => { c.ExternalCredentialProvider = ExternalCredentialProvider.OnePassword; c.UserViaAPI = "op://Work/A"; }));
            folder.AddChild(Connection(c => { c.ExternalCredentialProvider = ExternalCredentialProvider.OnePassword; c.UserViaAPI = "op://Work/A"; }));
            folder.AddChild(Connection(c =>
            {
                c.RDGatewayExternalCredentialProvider = ExternalCredentialProvider.OnePassword;
                c.RDGatewayUserViaAPI = "op://Work/Gateway";
            }));
            folder.AddChild(Connection(c => { c.ExternalCredentialProvider = ExternalCredentialProvider.None; c.UserViaAPI = "op://Work/Ignored"; }));
            ConnectionTreeModel model = new();
            model.AddRootNode(root);

            var references = OnePasswordStartupSignIn.CollectReferences(model);

            Assert.That(references.OrderBy(r => r), Is.EqualTo(new[] { "op://Work/A", "op://Work/Gateway" }));
        }

        private static ConnectionInfo Connection(System.Action<ConnectionInfo> configure)
        {
            ConnectionInfo connection = new();
            connection.Inheritance.TurnOffInheritanceCompletely();
            configure(connection);
            return connection;
        }
    }
}
