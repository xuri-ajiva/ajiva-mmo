using System.Numerics;

namespace Engine.Client.Audio;

/// <summary>Plays the <see cref="TestSounds"/> in a fixed order, for checking by ear.</summary>
public static class AudioTest
{
    /// <param name="listener">Everything is placed around it.</param>
    /// <param name="say">Gets what is about to be heard.</param>
    public static async Task RunAsync(IAudio audio, AudioListener listener, Action<string> say, CancellationToken cancellation)
    {
        var forward = Vector3.Cross(Vector3.UnitY, listener.Right);
        audio.SetListener(listener);

        say("Without a place: shot, hit, break");
        audio.Play(TestSounds.Shot);
        await Task.Delay(700, cancellation);
        audio.Play(TestSounds.Hit);
        await Task.Delay(500, cancellation);
        audio.Play(TestSounds.Break);
        await Task.Delay(1000, cancellation);

        say("Shots from the left, the middle and the right, 5 m away");
        for (var side = -1; side <= 1; side++)
        {
            audio.PlayAt(TestSounds.Shot, listener.Position + 5 * (side == 0 ? forward : side * listener.Right));
            await Task.Delay(700, cancellation);
        }

        say("Shots ahead from 5, 20, 80 and 200 m");
        foreach (var distance in (i32[])[5, 20, 80, 200])
        {
            audio.PlayAt(TestSounds.Shot, listener.Position + distance * forward);
            await Task.Delay(700, cancellation);
        }

        say("The same shot as pistol, rifle and sniper rifle");
        foreach (var pitch in (f32[])[1.4f, 1, 0.7f])
        {
            audio.Play(TestSounds.Shot, 0.8f, pitch);
            await Task.Delay(700, cancellation);
        }

        say("A beam that circles around you once, then gets higher and stops without a click");
        using (var beam = audio.LoopAt(TestSounds.Beam, listener.Position + 4 * forward))
        {
            for (var i = 0; i <= 200; i++)
            {
                var (sin, cos) = MathF.SinCos(i * MathF.Tau / 200);
                beam.Position = listener.Position + 4 * (cos * forward + sin * listener.Right);
                await Task.Delay(15, cancellation);
            }

            for (var i = 0; i <= 50; i++)
            {
                beam.Pitch = 1 + i / 50f;
                await Task.Delay(15, cancellation);
            }
        }

        await Task.Delay(500, cancellation);
        say("Three times 150 breaking targets at once, more than there are voices: loud, but without crackling");
        var random = new Random(5);
        for (var burst = 0; burst < 3; burst++)
        {
            for (var i = 0; i < 150; i++)
            {
                var offset = new Vector3(random.NextSingle() - 0.5f, 0, random.NextSingle() - 0.5f) * 80;
                audio.PlayAt(TestSounds.Break, listener.Position + offset, 0.3f, 0.7f + 0.6f * random.NextSingle());
            }

            await Task.Delay(400, cancellation);
        }

        await Task.Delay(1000, cancellation);
    }
}
