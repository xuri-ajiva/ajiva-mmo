namespace Engine.Common.Core.Systems;

/// <param name="catchingUp">See <see cref="CatchingUp"/>.</param>
public readonly ref struct UpdateInfo(u64 ticks, f32 deltaTime, f32 totalTime, bool catchingUp = false)
{
    public UpdateInfo(AjivaClock updateClock) : this(
        updateClock.Ticks,
        (f32)updateClock.DeltaTime.TotalSeconds,
        (f32)updateClock.Total.TotalSeconds)
    {
    }

    public readonly u64 Ticks = ticks;
    public readonly f32 DeltaTime = deltaTime;
    public readonly f32 TotalTime = totalTime;

    /// <summary>
    /// The next tick is already due and follows at once. Work whose result only the latest tick needs can wait for it.
    /// </summary>
    public readonly bool CatchingUp = catchingUp;
}


public interface IAjivaLayer
{
    void Attach();
    void Update(UpdateInfo info);
    void Detach();
    ref bool Enabled { get; }
}

public interface IUiRenderLayer : IAjivaLayer
{
    void RenderUi(UpdateInfo info);
}