using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core;
using Engine.Common.Core.Animation;
using Engine.Common.Core.Assets;
using GlmSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class SkinningTests
{
    [Fact]
    public async Task GpuSkinning_MatchesCpuReferenceAndUpdatesMeshletBounds()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddMetrics();
        builder.Services.AddSingleton(new Instrumentation("SkinningTests", "1.0.0"));
        builder.Services.AddWebGpu(builder.Configuration, DawnFeatures.ForMultiThreadedDevice);
        builder.Services.AddService<ResourceManager>();
        using var host = builder.Build();

        try
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (GpuUnavailableException)
        {
            Assert.Skip("No WebGPU adapter available on this machine.");
            return;
        }

        try
        {
            var loader = host.Services.GetRequiredService<ResourceManager>();
            var gpu = loader.Gpu;
            gpu.Device.PushErrorScope(ErrorFilter.Validation);
            var shaders = new CompiledShaderManager();
            using var pipeline = new SkinningPipeline(loader,
                shaders.GetCurrentShader<ISkinningShader>(),
                shaders.GetCurrentShader<ISkinningBoundsShader>());

            // Simple 2-bone triangle with mixed weights (1,0), (0.5,0.5), (0,1).
            SceneVertex[] restVerts =
            [
                Vertex(new vec3(0, 0, 0), new vec3(0, 0, 1), new vec4(1, 0, 0, 1), new vec2(0, 0)),
                Vertex(new vec3(1, 1, 0), new vec3(0, 0, 1), new vec4(1, 0, 0, 1), new vec2(1, 0.5f)),
                Vertex(new vec3(0, 2, 0), new vec3(0, 0, 1), new vec4(1, 0, 0, -1), new vec2(0.5f, 1)),
            ];
            uint[] indices = [0, 1, 2];
            SkinVertex[] skinVerts =
            [
                new(new uvec4(0, 0, 0, 0), new vec4(1f, 0f, 0f, 0f)),
                new(new uvec4(0, 1, 0, 0), new vec4(0.5f, 0.5f, 0f, 0f)),
                new(new uvec4(1, 0, 0, 0), new vec4(1f, 0f, 0f, 0f)),
            ];

            var skeleton = new SkeletonData(
            [
                new SkeletonBone("Root", -1, Vector3.Zero, Quaternion.Identity, Vector3.One, Matrix4x4.Identity, new Vector3(0, 0.5f, 0), 1f),
                new SkeletonBone("Upper", 0, new Vector3(0, 1, 0), Quaternion.Identity, Vector3.One, Matrix4x4.CreateTranslation(0, -1, 0), new Vector3(0, 0.5f, 0), 1f),
            ]);

            var meshlets = MeshletBuilder.Build(restVerts, indices);
            var template = meshlets with
            {
                Meshlets = [.. meshlets.Meshlets], Runs = [.. meshlets.Runs], Vertices = [.. meshlets.Vertices],
            };
            var skinRange = loader.SceneBuffers.UploadSkinVertices(skinVerts);
            using var restMesh = loader.CreatePbrMesh("TestRest", restVerts, meshlets,
                new SkinnedMeshInfo(skeleton, skinRange, template));
            using var destMesh = loader.CreateSkinnedMeshInstance("TestSkinned", restMesh);

            // Rotate Upper bone +90 deg around +Z at pivot (0, 1, 0).
            BonePose[] local =
            [
                new(Vector3.Zero, Quaternion.Identity, Vector3.One),
                new(new Vector3(0, 1, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f), Vector3.One),
            ];
            var model = new Matrix4x4[2];
            var skinMats = new Matrix4x4[2];
            PoseEvaluator.ComputeSkinningMatrices(skeleton, local, model, skinMats);
            var bounds = PoseEvaluator.ComputePoseBounds(skeleton, model, (Vector3.Zero, 2f));

            pipeline.BeginFrame();
            pipeline.Queue(restMesh, destMesh, skinMats, bounds);

            var vertStride = (ulong)Unsafe.SizeOf<SceneVertex>();
            var meshletStride = (ulong)Unsafe.SizeOf<Meshlet>();
            using var vertReadback = gpu.Device.CreateBuffer(new BufferDescriptor
            {
                Label = "VertReadback",
                Usage = BufferUsage.CopyDst | BufferUsage.MapRead,
                Size = vertStride * 3,
            });
            using var meshletReadback = gpu.Device.CreateBuffer(new BufferDescriptor
            {
                Label = "MeshletReadback",
                Usage = BufferUsage.CopyDst | BufferUsage.MapRead,
                Size = meshletStride,
            });

            using (var enc = gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "TestSkin" }))
            {
                pipeline.Dispatch(enc, gpu.Queue);
                enc.CopyBufferToBuffer(loader.SceneBuffers.Vertices.Buffer,
                    destMesh.Geometry.Vertices.First * vertStride, vertReadback, 0, vertStride * 3);
                enc.CopyBufferToBuffer(loader.SceneBuffers.Meshlets.Buffer,
                    destMesh.Geometry.Meshlets.First * meshletStride, meshletReadback, 0, meshletStride);
                gpu.Queue.Submit([enc.Finish()]);
            }

            var (errorType, message) = await gpu.Device.PopErrorScopeAsync().WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(errorType == ErrorType.NoError, $"WebGPU validation error: {errorType}: {message}");

            var actualVerts = await ReadBufferAsync<SceneVertex>(gpu, vertReadback, 3);
            var actualMeshlets = await ReadBufferAsync<Meshlet>(gpu, meshletReadback, 1);

            // Vertex 0: 100% Root => stays at (0, 0, 0).
            AssertVecNear(new Vector3(0, 0, 0), actualVerts[0].Position);
            AssertVecNear(new Vector3(0, 0, 1), actualVerts[0].Normal);
            AssertVecNear(new Vector3(1, 0, 0), actualVerts[0].Tangent.xyz);
            Assert.Equal(1f, actualVerts[0].Tangent.w);

            // Vertex 2: 100% Upper => (0, 2, 0) rotated +90 deg around (0, 1, 0) => (-1, 1, 0), tangent (1,0,0) => (0,1,0).
            AssertVecNear(new Vector3(-1, 1, 0), actualVerts[2].Position);
            AssertVecNear(new Vector3(0, 0, 1), actualVerts[2].Normal);
            AssertVecNear(new Vector3(0, 1, 0), actualVerts[2].Tangent.xyz);
            Assert.Equal(-1f, actualVerts[2].Tangent.w);
            Assert.Equal(0.5f, actualVerts[2].Tex0Coord.x);
            Assert.Equal(1f, actualVerts[2].Tex0Coord.y);

            // Vertex 1: 50% Root * (1,1,0) + 50% Upper * (1,1,0) = 0.5*(1,1,0) + 0.5*(0,2,0) = (0.5, 1.5, 0).
            AssertVecNear(new Vector3(0.5f, 1.5f, 0), actualVerts[1].Position);

            // Meshlet bounds recomputed on GPU from skinned positions: min=(-1,0,0), max=(0.5,1.5,0) => center=(-0.25,0.75,0).
            Assert.Equal(2f, actualMeshlets[0].ConeCutoff);
            AssertVecNear(new Vector3(-0.25f, 0.75f, 0), actualMeshlets[0].Center);
            var expectedRadius = MathF.Max(
                Vector3.Distance(new Vector3(-0.25f, 0.75f, 0), new Vector3(0, 0, 0)),
                MathF.Max(
                    Vector3.Distance(new Vector3(-0.25f, 0.75f, 0), new Vector3(0.5f, 1.5f, 0)),
                    Vector3.Distance(new Vector3(-0.25f, 0.75f, 0), new Vector3(-1, 1, 0))));
            Assert.InRange(actualMeshlets[0].Radius, expectedRadius - 1e-3f, expectedRadius + 1e-3f);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<T[]> ReadBufferAsync<T>(GpuContext gpu, WebGpuSharp.Buffer buffer, int count)
        where T : unmanaged
    {
        var status = await buffer.MapAsync(MapMode.Read).WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(MapAsyncStatus.Success, status);
        var result = new T[count];
        try
        {
            buffer.GetConstMappedRange<T>(0, (nuint)count, mapped => mapped.CopyTo(result));
        }
        finally
        {
            buffer.Unmap();
        }

        return result;
    }

    private static SceneVertex Vertex(vec3 pos, vec3 norm, vec4 tan, vec2 uv) => new()
    {
        Position = pos,
        Normal = norm,
        Tangent = tan,
        Tex0Coord = uv,
        Tex1Coord = uv,
    };

    private static void AssertVecNear(Vector3 expected, vec3 actual, float eps = 1e-3f)
    {
        var v = new Vector3(actual.x, actual.y, actual.z);
        Assert.True(Vector3.Distance(expected, v) <= eps, $"Expected {expected}, got {v}");
    }
}
