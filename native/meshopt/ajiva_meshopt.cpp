#include "ajiva_meshopt.h"

#include <assert.h>
#include <float.h>
#include <math.h>
#include <meshoptimizer.h>

#include <algorithm>
#include <vector>

// Normal (3) and two sets of texture coordinates (2 each).
constexpr size_t AttributeCount = 7;
constexpr size_t FirstTexture = 3;

// Simplifies with weights that fit the patch. An attribute's error counts as its difference times weight times the
// patch's extent. For texture coordinates that shall be how far the texture slides over the surface, so that it is
// measured like a wrong position: their weight is how much surface one unit of them covers, over the extent.
static size_t simplifyPatch(unsigned int* destination, const unsigned int* indices, size_t index_count,
    const float* positions, size_t vertex_count, size_t positions_stride, const float* attributes, size_t attributes_stride,
    const float* attribute_weights, size_t attribute_count, const unsigned char* vertex_lock, size_t target_index_count,
    float target_error, unsigned int options, float* result_error)
{
    assert(attribute_count == AttributeCount);
    float low[3] = {FLT_MAX, FLT_MAX, FLT_MAX};
    float high[3] = {-FLT_MAX, -FLT_MAX, -FLT_MAX};
    double surface = 0;
    double texture[2] = {};
    for (size_t i = 0; i < index_count; i += 3)
    {
        const float* p[3];
        for (size_t corner = 0; corner < 3; corner++)
        {
            p[corner] = positions + indices[i + corner] * (positions_stride / sizeof(float));
            for (int axis = 0; axis < 3; axis++)
            {
                low[axis] = std::min(low[axis], p[corner][axis]);
                high[axis] = std::max(high[axis], p[corner][axis]);
            }
        }

        const float a[3] = {p[1][0] - p[0][0], p[1][1] - p[0][1], p[1][2] - p[0][2]};
        const float b[3] = {p[2][0] - p[0][0], p[2][1] - p[0][1], p[2][2] - p[0][2]};
        const float n[3] = {a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
        surface += sqrtf(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
        for (size_t set = 0; set < 2; set++)
        {
            const float* t[3];
            for (size_t corner = 0; corner < 3; corner++)
                t[corner] = attributes + indices[i + corner] * (attributes_stride / sizeof(float)) + FirstTexture + set * 2;
            texture[set] += fabsf((t[1][0] - t[0][0]) * (t[2][1] - t[0][1]) - (t[1][1] - t[0][1]) * (t[2][0] - t[0][0]));
        }
    }

    const float extent = std::max({high[0] - low[0], high[1] - low[1], high[2] - low[2]});
    float weights[AttributeCount];
    std::copy_n(attribute_weights, AttributeCount, weights);
    for (size_t set = 0; set < 2; set++)
        weights[FirstTexture + set * 2] = weights[FirstTexture + set * 2 + 1] =
            extent > 0 && texture[set] > 0 ? float(sqrt(surface / texture[set])) / extent : 0;
    return meshopt_simplifyWithAttributes(destination, indices, index_count, positions, vertex_count, positions_stride,
        attributes, attributes_stride, weights, AttributeCount, vertex_lock, target_index_count, target_error, options,
        result_error);
}

#define CLUSTERLOD_IMPLEMENTATION
#define meshopt_simplifyWithAttributes simplifyPatch
#include <clusterlod.h>
#undef meshopt_simplifyWithAttributes

namespace
{
struct Hierarchy : ajiva_mesh_hierarchy
{
    std::vector<ajiva_mesh_group> group_list;
    std::vector<ajiva_mesh_cluster> cluster_list;
    std::vector<uint32_t> index_list;
};
} // namespace

extern "C" {

uint32_t ajiva_meshopt_abi_version(void) { return AJIVA_MESHOPT_ABI_VERSION; }

const ajiva_mesh_hierarchy* ajiva_meshopt_build_hierarchy(const float* positions, const float* attributes,
    uint32_t vertex_count, const uint32_t* indices, uint32_t index_count, uint32_t max_triangles)
{
    constexpr float Weights[AttributeCount] = {0.5f, 0.5f, 0.5f};
    constexpr unsigned TextureCoordinates = 0b1111u << FirstTexture;

    clodMesh mesh = {};
    mesh.indices = indices;
    mesh.index_count = index_count;
    mesh.vertex_count = vertex_count;
    mesh.vertex_positions = positions;
    mesh.vertex_positions_stride = 3 * sizeof(float);
    mesh.vertex_attributes = attributes;
    mesh.vertex_attributes_stride = AttributeCount * sizeof(float);
    mesh.attribute_weights = Weights;
    mesh.attribute_count = AttributeCount;
    mesh.attribute_protect_mask = TextureCoordinates;

    clodConfig config = clodDefaultConfig(max_triangles);
    config.partition_sort = true;

    auto* result = new Hierarchy();
    clodBuild(config, mesh,
        [&](clodGroup group, const clodCluster* clusters, size_t cluster_count) -> int {
            const uint32_t id = uint32_t(result->group_list.size());
            const clodBounds& bounds = group.simplified;
            result->group_list.push_back({{bounds.center[0], bounds.center[1], bounds.center[2]}, bounds.radius,
                bounds.error, uint32_t(group.depth)});
            for (size_t i = 0; i < cluster_count; i++)
            {
                const clodCluster& cluster = clusters[i];
                result->cluster_list.push_back(
                    {uint32_t(result->index_list.size()), uint32_t(cluster.index_count), id, cluster.refined});
                result->index_list.insert(result->index_list.end(), cluster.indices, cluster.indices + cluster.index_count);
            }
            return int(id);
        });

    result->groups = result->group_list.data();
    result->clusters = result->cluster_list.data();
    result->indices = result->index_list.data();
    result->group_count = uint32_t(result->group_list.size());
    result->cluster_count = uint32_t(result->cluster_list.size());
    result->index_count = uint32_t(result->index_list.size());
    return result;
}

void ajiva_meshopt_free_hierarchy(const ajiva_mesh_hierarchy* hierarchy)
{
    delete static_cast<const Hierarchy*>(hierarchy);
}

} // extern "C"
