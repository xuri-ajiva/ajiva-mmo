namespace Client.Wgsl;

/// <summary>
/// Serves the shaders compiled into this assembly, whose WGSL the generator produced at build time. For hosts that
/// cannot compile C# at runtime (the browser, Native AOT), so they never reload shaders.
/// </summary>
public sealed class CompiledShaderManager : IShaderManager
{
    // Listed explicitly rather than found by reflection, so trimming keeps them and a missing one fails loudly.
    private readonly IWgslShader[] _shaders =
    [
        new ClusterLightCullingShader(),
        new FogScatterShader(),
        new FogIntegrateShader(),
        new SceneMergeShader(),
        new LuminanceHistogramShader(),
        new ExposureShader(),
        new DefocusFocusShader(),
        new DefocusPrepareShader(),
        new DefocusSplitShader(),
        new DefocusReachShader(),
        new DefocusGatherShader(),
        new DefocusLampShader(),
        new DefocusMergeShader(),
        new BlurDownShader(),
        new BlurUpShader(),
        new BlitShader(),
        new CompositorShader(),
        new InstanceCullShader(),
        new MeshletCullShader(),
        new HiddenMeshletShader(),
        new DepthPyramidCopyShader(),
        new DepthPyramidCopyMultisampledShader(),
        new DepthPyramidReduceShader(),
        new SkyShader(),
        new CubeDownsampleShader(),
        new ColorDownsampleShader(),
        new SkyReflectionShader(),
        new SkyIrradianceShader(),
        new ProbeSkyShader(),
        new ProbeCaptureShader(),
        new ProbePrefilterShader(),
        new ProbeIrradianceShader(),
        new VisibilityShader(),
        new VisibilityResolveShader(),
        new SurfaceClassifyShader(),
        new SurfaceArgumentsShader(),
        new SurfaceSortShader(),
        new PbrMaterialShader(),
        new IndirectCompositeShader(),
        new SurfaceRoughnessShader(),
        new DrawArgumentsShader(),
        new MeshletIndexShader(),
        new DeferredShader(),
        new GizmoShader(),
        new DebugLineShader(),
        new ImGuiShader(),
        new ObjectSamplingShader(),
        new PbrDeferredLightingShader(),
        new PbrForwardShader(),
        new PbrDepthPrepassShader(),
        new ShadowDepthShader(),
        new VisibilityBitmaskShader(),
        new IndirectAccumulateShader(),
        new IndirectDenoiseShader(),
        new NearestDepthShader(),
        new ReflectionTraceShader(),
        new ReflectionAccumulateShader(),
        new PbrGBufferShader(),
        new RmlShader(),
        new TempleShader(),
        new SkinningShader(),
        new SkinningBoundsShader(),
        new ParticleEmitShader(),
        new ParticleSimulateShader(),
        new ParticleLightAccumShader(),
        new ParticleLightBuildShader(),
        new ParticleLightResolveShader(),
        new ParticleLightShadowShader(),
        new ParticleSolidShader(),
        new ParticleRenderShader(),
    ];

    /// <summary>Every shader of this build, one instance each.</summary>
    public IReadOnlyList<IWgslShader> Shaders => _shaders;

    /// <exception cref="InvalidOperationException">No compiled shader implements <typeparamref name="T"/>.</exception>
    public T GetCurrentShader<T>() where T : IWgslShader
    {
        foreach (var shader in _shaders)
        {
            if (shader is T match) return match;
        }

        throw new InvalidOperationException($"No compiled shader implements {typeof(T).Name}.");
    }
}
