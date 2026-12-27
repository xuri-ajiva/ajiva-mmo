using System;
using System.Linq;
using Engine.Generators.Core.Network;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Tests.Generators;

/// <summary>
/// The <c>MaxPayloadBytes</c> and <c>SendBufferBytes</c> arguments of <c>[RpcSystem]</c>: what the generator emits
/// and which combinations it rejects. Only the generator's own output is checked, so the Common types are stubs.
/// </summary>
public class RpcLimitsGeneratorTests
{
    private const string Stubs = """
        namespace Engine.Common.Core.Networking.Rpc
        {
            public interface IRpcSystem;

            [System.AttributeUsage(System.AttributeTargets.Interface)]
            public sealed class RpcSystemAttribute(string name, int version) : System.Attribute
            {
                public int MaxPayloadBytes { get; set; }
                public long SendBufferBytes { get; set; }
                public RpcDispatch Dispatch { get; set; }
            }

            public enum RpcDispatch { Default, OnArrival }
        }
        """;

    private static (Diagnostic[] Diagnostics, string Generated) Run(string arguments)
    {
        var source = $$"""
            using Engine.Common.Core.Networking.Rpc;
            namespace Tests.Generators;
            [RpcSystem("tests.limits", 1{{arguments}})]
            public interface ILimits : IRpcSystem
            {
                void Call(int value);
            }
            """;
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
#pragma warning disable EPS10 // The optional cryptoPublicKey defaults to a default ImmutableArray, which Roslyn reads as empty.
        var compilation = CSharpCompilation.Create("RpcLimits",
            [CSharpSyntaxTree.ParseText(Stubs, parse), CSharpSyntaxTree.ParseText(source, parse)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
#pragma warning restore EPS10
        var driver = CSharpGeneratorDriver.Create([new RpcSourceGenerator().AsSourceGenerator()], parseOptions: parse)
            .RunGenerators(compilation, TestContext.Current.CancellationToken);
        var result = driver.GetRunResult();
        return (result.Diagnostics.ToArray(),
            string.Join(Environment.NewLine, result.GeneratedTrees.Select(tree => tree.ToString())));
    }

    private static string[] AttributeErrors(Diagnostic[] diagnostics) =>
        diagnostics.Where(d => d.Id == "RPC006").Select(d => d.GetMessage()).ToArray();

    [Fact]
    public void Without_arguments_the_descriptor_uses_the_default_payload_and_the_shared_budget()
    {
        var (diagnostics, generated) = Run("");

        Assert.Empty(AttributeErrors(diagnostics));
        Assert.Contains("MaxPayloadBytes => global::Engine.Common.Core.Networking.Rpc.RpcLimits.DefaultMaxPayloadBytes;", generated);
        Assert.Contains("SendBufferBytes => 0L;", generated);
        Assert.Contains("DispatchMode => (global::Engine.Common.Core.Networking.Rpc.RpcDispatch)0;", generated);
    }

    [Fact]
    public void The_dispatch_mode_is_emitted()
    {
        var (diagnostics, generated) = Run(", Dispatch = RpcDispatch.OnArrival");

        Assert.Empty(AttributeErrors(diagnostics));
        Assert.Contains("DispatchMode => (global::Engine.Common.Core.Networking.Rpc.RpcDispatch)1;", generated);
    }

    [Fact]
    public void A_larger_payload_with_its_own_budget_is_emitted()
    {
        var (diagnostics, generated) = Run(", MaxPayloadBytes = 256 * 1024 * 1024, SendBufferBytes = 1024L * 1024 * 1024");

        Assert.Empty(AttributeErrors(diagnostics));
        Assert.Contains("MaxPayloadBytes => 268435456;", generated);
        Assert.Contains("SendBufferBytes => 1073741824L;", generated);
    }

    [Theory]
    [InlineData(", MaxPayloadBytes = -1", "MaxPayloadBytes must be 1 to")]
    [InlineData(", MaxPayloadBytes = 1073741825, SendBufferBytes = 4294967296", "MaxPayloadBytes must be 1 to")]
    [InlineData(", SendBufferBytes = -5", "SendBufferBytes must not be negative")]
    [InlineData(", MaxPayloadBytes = 128 * 1024 * 1024", "needs its own SendBufferBytes")]
    [InlineData(", MaxPayloadBytes = 1024, SendBufferBytes = 1029", "must fit one maximum-size message")]
    [InlineData(", SendBufferBytes = 1024", "must fit one maximum-size message")]
    public void Invalid_limits_are_reported(string arguments, string expected)
    {
        var (diagnostics, _) = Run(arguments);

        Assert.Contains(AttributeErrors(diagnostics), message => message.Contains(expected));
    }

    [Fact]
    public void A_budget_that_fits_exactly_one_maximum_message_is_accepted()
    {
        var (diagnostics, _) = Run(", MaxPayloadBytes = 1024, SendBufferBytes = 1030");

        Assert.Empty(AttributeErrors(diagnostics));
    }
}
