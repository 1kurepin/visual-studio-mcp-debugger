using System.Linq;
using System.Threading.Tasks;
using Xunit;
using Server = VsDbgMcp.Tests.EventDigestTests.Server;

namespace VsDbgMcp.Tests
{
    public partial class ShimIntegrationTests
    {
        [Fact]
        public async Task Managed_stdio_catalog_is_compact_and_the_default_remains_full()
        {
            using var standard = await Server.StartAsync(_dir);
            using var full = await Server.StartAsync(_dir, "full");
            using var managed = await Server.StartAsync(_dir, "managed");
            var standardTools = (await standard.ListToolsAsync()).GetProperty("tools");
            var fullTools = (await full.ListToolsAsync()).GetProperty("tools");
            var managedTools = (await managed.ListToolsAsync()).GetProperty("tools");
            var fullNames = fullTools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();
            var managedNames = managedTools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();

            Assert.Equal(60, standardTools.GetArrayLength());
            Assert.Equal(standardTools.GetRawText(), fullTools.GetRawText());
            Assert.Equal(29, managedNames.Length);
            Assert.All(managedNames, name => Assert.Contains(name, fullNames));
            Assert.DoesNotContain(managedNames, name => new[] { "stop", "restart", "memory", "disasm", "scratch", "capture" }.Contains(name));
            Assert.Contains("operation_status", managedNames);
            var managedFreeze = managedTools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "freeze");
            var freezeRequired = managedFreeze.GetProperty("inputSchema").GetProperty("required")
                .EnumerateArray().Select(property => property.GetString()).OrderBy(name => name);
            Assert.Equal(new[] { "frozen", "generation", "instance", "pid", "stopId", "thread" }, freezeRequired);
            var fullFreeze = standardTools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "freeze");
            Assert.False(fullFreeze.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("stopId", out _));
            Assert.Contains("debug_state", managed.Initialized.GetProperty("instructions").GetString());

            var eval = managedTools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "eval")
                .GetProperty("inputSchema").GetProperty("properties");
            Assert.False(eval.TryGetProperty("typeModule", out _));
            Assert.False(eval.TryGetProperty("raw", out _));
            Assert.False(eval.GetProperty("allowSideEffects").GetProperty("default").GetBoolean());
            var vars = managedTools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "vars")
                .GetProperty("inputSchema").GetProperty("properties");
            Assert.False(vars.GetProperty("sharedAddresses").GetProperty("default").GetBoolean());
            Assert.True(managedTools.GetRawText().Length < fullTools.GetRawText().Length * 0.6);
        }

        [Theory]
        [InlineData(11)]
        [InlineData(Names.ManagedInspectionContract)]
        public async Task Managed_stdio_reads_use_bounded_Rpcs_or_report_the_older_host(int contract)
        {
            _host.HostContract = contract;
            using var client = await Server.StartAsync(_dir, "managed");
            var frame = await client.CallAsync("frame", new { maxVariables = 1000 });
            var expand = await client.CallAsync("expand", new { reference = "values", depth = 10 });

            if (contract < Names.ManagedInspectionContract)
            {
                Assert.True(frame.GetProperty("isError").GetBoolean());
                Assert.True(expand.GetProperty("isError").GetBoolean());
                Assert.Contains("Use vars", frame.GetProperty("content").EnumerateArray().Last().GetProperty("text").GetString());
                Assert.Null(_host.LastManagedFrameLimit);
                Assert.Null(_host.LastManagedExpandDepth);
            }
            else
            {
                Assert.False(frame.TryGetProperty("isError", out var frameError) && frameError.GetBoolean());
                Assert.False(expand.TryGetProperty("isError", out var expandError) && expandError.GetBoolean());
                Assert.Equal(100, _host.LastManagedFrameLimit);
                Assert.Equal(3, _host.LastManagedExpandDepth);
            }
        }
    }
}
