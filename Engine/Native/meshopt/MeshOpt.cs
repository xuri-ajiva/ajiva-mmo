// C# declarations for ajiva_meshopt.h. Keep the two files in step: change a signature in both, and bump
// AJIVA_MESHOPT_ABI_VERSION and AbiVersion together. Compiled into Engine.Server.Core (see its .csproj).
using System.Numerics;
using System.Runtime.InteropServices;

namespace Ajiva.Native;

internal static unsafe partial class MeshOpt
{
    public const string Library = "ajiva_meshopt";

    /// <summary>AJIVA_MESHOPT_ABI_VERSION of the header these declarations match.</summary>
    public const uint AbiVersion = 2;

    [StructLayout(LayoutKind.Sequential)]
    public readonly struct Group
    {
        public readonly Vector3 Center;
        public readonly float Radius;
        public readonly float Error;
        public readonly uint Level;
    }

    [StructLayout(LayoutKind.Sequential)]
    public readonly struct Cluster
    {
        public readonly uint FirstIndex;
        public readonly uint IndexCount;
        public readonly uint Group;
        public readonly int Refined;
    }

    [StructLayout(LayoutKind.Sequential)]
    public readonly struct Hierarchy
    {
        public readonly Group* Groups;
        public readonly Cluster* Clusters;
        public readonly uint* Indices;
        public readonly uint GroupCount;
        public readonly uint ClusterCount;
        public readonly uint IndexCount;
    }

    [LibraryImport(Library, EntryPoint = "ajiva_meshopt_abi_version")]
    public static partial uint AbiVersionOfLibrary();

    [LibraryImport(Library, EntryPoint = "ajiva_meshopt_build_hierarchy")]
    public static partial Hierarchy* BuildHierarchy(Vector3* positions, float* attributes, uint vertexCount,
        uint* indices, uint indexCount, uint maxTriangles);

    [LibraryImport(Library, EntryPoint = "ajiva_meshopt_free_hierarchy")]
    public static partial void FreeHierarchy(Hierarchy* hierarchy);
}
