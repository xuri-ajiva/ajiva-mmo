// C API over meshoptimizer's cluster hierarchy builder (demo/clusterlod.h), for the asset cooker.
//
// The hierarchy is made of clusters of triangles in groups. Every group is simplified as one, with its outer edge kept,
// and cut into clusters again, which form groups with their neighbours. Drawing all clusters whose own error is within
// a limit and whose group's error isn't gives a closed surface for any limit.
// Thread-safe. The C# declarations are in MeshOpt.cs next to this file; change both together.
#pragma once

#include <stdint.h>

#if defined(_WIN32)
#  if defined(AJIVA_MESHOPT_IMPLEMENTATION)
#    define AJIVA_MESHOPT_API __declspec(dllexport)
#  else
#    define AJIVA_MESHOPT_API __declspec(dllimport)
#  endif
#else
#  define AJIVA_MESHOPT_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Bumped when a signature or the meaning of a parameter changes.
#define AJIVA_MESHOPT_ABI_VERSION 2
AJIVA_MESHOPT_API uint32_t ajiva_meshopt_abi_version(void);

typedef struct ajiva_mesh_group
{
    // A sphere around all geometry the group was made from.
    float center[3];
    float radius;
    // How far the group's simplified form is from the original, in mesh units. FLT_MAX if there is none.
    float error;
    // The simplification steps its clusters went through.
    uint32_t level;
} ajiva_mesh_group;

typedef struct ajiva_mesh_cluster
{
    uint32_t first_index;
    uint32_t index_count;
    uint32_t group;
    // The group this cluster is a simplified part of, or -1 for original triangles.
    int32_t refined;
} ajiva_mesh_cluster;

typedef struct ajiva_mesh_hierarchy
{
    const ajiva_mesh_group* groups;
    const ajiva_mesh_cluster* clusters;
    // Triangle corners, as indices of the vertices passed in.
    const uint32_t* indices;
    uint32_t group_count;
    uint32_t cluster_count;
    uint32_t index_count;
} ajiva_mesh_hierarchy;

// positions: 3 floats per vertex. attributes: 7 per vertex, normal and two sets of texture coordinates; edges where
// those break are kept. A set that is the same everywhere doesn't count. Clusters get at most max_triangles triangles
// (4 to 256) and as many vertices.
// Groups come level by level, neighbours mostly near each other, and clusters in the order of their groups.
// Free the result with ajiva_meshopt_free_hierarchy.
AJIVA_MESHOPT_API const ajiva_mesh_hierarchy* ajiva_meshopt_build_hierarchy(const float* positions,
    const float* attributes, uint32_t vertex_count, const uint32_t* indices, uint32_t index_count,
    uint32_t max_triangles);
AJIVA_MESHOPT_API void ajiva_meshopt_free_hierarchy(const ajiva_mesh_hierarchy* hierarchy);

#ifdef __cplusplus
}
#endif
