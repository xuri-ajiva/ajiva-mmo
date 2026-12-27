using System.Numerics;
using System.Runtime.Intrinsics;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>
/// How clients receive a component: usually fewer bits than the component has. Named in
/// <see cref="EcsComponentAttribute.WireFormat"/>.
/// </summary>
public interface IWireFormat<TSelf, T> where TSelf : struct, IWireFormat<TSelf, T> where T : struct
{
    static abstract TSelf Encode(in T value, in WireFrame frame);
    T Decode(in WireFrame frame);
}

/// <summary>The box a group of entities is in, which both ends know, so positions only need their offset in it.</summary>
public readonly record struct WireFrame(Vector3 Origin, Vector3 Size, i32 Level)
{
    public static WireFrame ForChunk(ChunkCoord chunk, SpacialGridInfo grid) => new(
        new Vector3((f32)chunk.X * grid.ChunkSize.X, (f32)chunk.Y * grid.ChunkSize.Y, (f32)chunk.Z * grid.ChunkSize.Z),
        new Vector3(grid.ChunkSize.X, grid.ChunkSize.Y, grid.ChunkSize.Z), chunk.Level);
}

/// <summary>
/// A position as 16 bits per axis, about 1 mm in a 32 m chunk. Reaches half the frame's size past each side: a server
/// keeps an entity that left its region in the last chunk there until another server took it over.
/// </summary>
[ExcludeFromInterception]
public readonly record struct PositionWire(u16 X, u16 Y, u16 Z) : IWireFormat<PositionWire, Position>
{
    public static PositionWire Encode(in Position value, in WireFrame frame)
    {
        var local = Vector3.Clamp((value.Value - frame.Origin) / frame.Size * 0.5f + new Vector3(0.25f), Vector3.Zero,
            Vector3.One) * u16.MaxValue;
        var rounded = Vector128.ConvertToInt32(Vector128.Round(local.AsVector128()));
        return new PositionWire((u16)rounded[0], (u16)rounded[1], (u16)rounded[2]);
    }

    public Position Decode(in WireFrame frame) =>
        new(frame.Origin + (new Vector3(X, Y, Z) / u16.MaxValue * 2 - new Vector3(0.5f)) * frame.Size) { Level = frame.Level };
}

/// <summary>A unit quaternion as 16 bits per component.</summary>
[ExcludeFromInterception]
public readonly record struct RotationWire(u16 X, u16 Y, u16 Z, u16 W) : IWireFormat<RotationWire, Rotation>
{
    public static RotationWire Encode(in Rotation value, in WireFrame frame)
    {
        var rotation = Vector4.Clamp(Quaternion.Normalize(value.Value).AsVector4(), -Vector4.One, Vector4.One);
        var packed = (rotation + Vector4.One) * 0.5f * u16.MaxValue;
        var rounded = Vector128.ConvertToInt32(Vector128.Round(packed.AsVector128()));
        return new RotationWire((u16)rounded[0], (u16)rounded[1], (u16)rounded[2], (u16)rounded[3]);
    }

    public Rotation Decode(in WireFrame frame) =>
        new(Quaternion.Normalize(new Quaternion(Unpack(X), Unpack(Y), Unpack(Z), Unpack(W))));

    private static f32 Unpack(u16 value) => value / (f32)u16.MaxValue * 2 - 1;
}
