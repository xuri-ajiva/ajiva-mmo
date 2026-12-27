using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Engine.Generators.Core.Network;

/// <summary>
/// Value-equality wrapper around <see cref="ImmutableArray{T}"/> so pipeline models stay cacheable
/// by the incremental generator driver.
/// </summary>
internal readonly struct EquatableArray<T>(ImmutableArray<T> array) : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    public static readonly EquatableArray<T> Empty = new(ImmutableArray<T>.Empty);

#pragma warning disable EPS11 // default(EquatableArray<T>) is valid: AsImmutableArray maps a default array to Empty.
    private readonly ImmutableArray<T> _array = array;
#pragma warning restore EPS11

    public ImmutableArray<T> AsImmutableArray() => _array.IsDefault ? ImmutableArray<T>.Empty : _array;
    public int Count => AsImmutableArray().Length;
    public T this[int index] => AsImmutableArray()[index];

    public bool Equals(EquatableArray<T> other) => AsImmutableArray().SequenceEqual(other.AsImmutableArray());
    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = 17;
            foreach (var item in AsImmutableArray())
                hash = hash * 31 + (item?.GetHashCode() ?? 0);
            return hash;
        }
    }

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)AsImmutableArray()).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal static class EquatableArrayExtensions
{
    public static EquatableArray<T> ToEquatableArray<T>(this IEnumerable<T> source) where T : IEquatable<T>
        => new(source.ToImmutableArray());
}

/// <summary>Location data that survives incremental caching (unlike <see cref="Location"/> itself).</summary>
internal sealed record LocationInfo(string FilePath, TextSpan Span, LinePositionSpan LineSpan)
{
    public Location ToLocation() => Location.Create(FilePath, Span, LineSpan);

    public static LocationInfo? From(Location? location)
    {
        if (location is null || location.SourceTree is null) return null;
        return new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
    }
}

internal sealed record DiagnosticInfo(DiagnosticDescriptor Descriptor, LocationInfo? Location, EquatableArray<string> Args)
{
    public Diagnostic ToDiagnostic()
        => Diagnostic.Create(Descriptor, Location?.ToLocation(), Args.Select(a => (object)a).ToArray());

    public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, Location? location, params string[] args)
        => new(descriptor, LocationInfo.From(location), args.ToEquatableArray());
}

/// <summary>How a single RPC parameter is put on and read off the wire.</summary>
internal sealed record RpcParameterModel(
    string Name,
    string DeclaredType,
    bool IsNullableValueType,
    // Statement that writes the value; "{0}" is the writer variable, "{1}" the value expression.
    string WriteFormat,
    // Expression that reads the value back; uses a variable named "reader".
    string ReadExpression,
    // Dispatch only: reads the value as a view into the payload instead of a copy. Valid while the handler runs.
    string? ViewReadExpression = null);

internal sealed record RpcMethodModel(
    string Name,
    ushort Id,
    string DebugSignature,
    EquatableArray<RpcParameterModel> Parameters);

internal sealed record RpcSystemModel(
    string? Namespace,
    string InterfaceFullName,
    string BaseName,
    string RpcName,
    int Version,
    string Signature,
    ulong SystemId,
    bool IsPublic,
    int MaxPayloadBytes,
    long SendBufferBytes,
    int Dispatch,
    string HintName,
    EquatableArray<RpcMethodModel> Methods,
    EquatableArray<string> MemoryPackTypes,
    EquatableArray<DiagnosticInfo> Diagnostics,
    LocationInfo? Location)
{
    public bool HasErrors => Diagnostics.Any(d => d.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);
}
