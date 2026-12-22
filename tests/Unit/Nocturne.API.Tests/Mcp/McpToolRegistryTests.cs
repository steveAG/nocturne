using System.Reflection;
using FluentAssertions;
using ModelContextProtocol.Server;
using Nocturne.API.Mcp;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Mcp;

public class McpToolRegistryTests
{
    private static IReadOnlyList<McpServerToolAttribute> ServedTools() =>
        typeof(McpToolRegistry).Assembly
            .GetTypes()
            .Where(type => type.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(type => type.GetMethods())
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>())
            .OfType<McpServerToolAttribute>()
            .ToList();

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_served_tool_is_in_the_registry_and_every_registry_entry_is_served()
    {
        ServedTools().Select(tool => tool.Name).Should().BeEquivalentTo(McpToolRegistry.ToolNames);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_served_tool_is_declared_read_only()
    {
        ServedTools().Should().OnlyContain(tool => tool.ReadOnly);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_scope_a_tool_needs_is_a_read_scope_a_client_may_request()
    {
        McpToolRegistry.Scopes.Should().OnlyContain(scope => Scope.IsReadScope(scope) && Scope.IsValid(scope));
    }

    [Fact]
    public void A_scope_that_implies_a_tools_scope_permits_it()
    {
        McpToolRegistry.IsPermitted(McpToolRegistry.GlucoseReadings, new HashSet<string> { Scope.GlucoseReadWrite })
            .Should().BeTrue("readwrite implies read");
        McpToolRegistry.IsPermitted(McpToolRegistry.GlucoseReadings, new HashSet<string> { Scope.FullAccess })
            .Should().BeTrue();
    }

    [Fact]
    public void A_scope_that_does_not_cover_a_tool_does_not_permit_it()
    {
        var granted = new HashSet<string> { Scope.GlucoseRead };

        McpToolRegistry.IsPermitted(McpToolRegistry.GlucoseReadings, granted).Should().BeTrue();
        McpToolRegistry.IsPermitted(McpToolRegistry.Treatments, granted).Should().BeFalse();
    }

    [Fact]
    public void A_tool_the_registry_does_not_name_is_never_permitted()
    {
        McpToolRegistry.IsPermitted("delete_everything", new HashSet<string> { Scope.FullAccess }).Should().BeFalse();
    }
}
