using System.Diagnostics;
using Client.Renderer.Resources;
using Common.Assets;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Assets;

/// <summary>A picture that a material file names.</summary>
/// <param name="File">Its full path.</param>
/// <param name="Id">What a cook of it is called.</param>
public readonly record struct MaterialTexture(string File, TextureKind Kind, AssetId Id);

/// <summary>
/// Shows the pictures of materials that are worked on as their files are, without a publish: those the catalog doesn't
/// have, and those that change. They are cooked in the background, with the fastest compression. Use from the UI thread.
/// </summary>
/// <param name="blobs">Where the renderer reads textures from.</param>
public sealed class MaterialTextures(IBlobStore blobs, MaterialPreviews previews, ILogger logger)
{
    /// <summary>A cook uses all cores, so more at a time would only make the first one arrive later.</summary>
    private const i32 CooksAtATime = 2;

    private static readonly TimeSpan CheckFilesEvery = TimeSpan.FromMilliseconds(250);
    private static readonly TextureCookOptions Fast = new(Bc7UberLevel: 0);

    private readonly Dictionary<AssetId, Picture> _pictures = [];
    private i64 _checked;

    /// <summary>Shows these from now on, and no others.</summary>
    public void Follow(IReadOnlySet<MaterialTexture> textures, Func<AssetId, bool>? catalogContains)
    {
        foreach (var picture in _pictures.Values.ToArray())
        {
            if (textures.Contains(picture.Texture)) continue;
            _pictures.Remove(picture.Texture.Id);
            previews.HideTexture(picture.Texture.Id);
        }

        foreach (var texture in textures)
            if (!_pictures.ContainsKey(texture.Id))
                _pictures[texture.Id] = new Picture
                {
                    Texture = texture,
                    Shown = catalogContains?.Invoke(texture.Id) == true ? WrittenAt(texture.File) : null,
                };
        _checked = 0;
    }

    /// <summary>What there is to say about a texture that doesn't show yet, or null.</summary>
    public string? StatusOf(AssetId texture) =>
        !_pictures.TryGetValue(texture, out var picture) ? null : picture.Cook is not null ? "Loading..." : picture.Problem;

    /// <summary>Shows what is ready, and looks for changed files a few times per second.</summary>
    public void Update()
    {
        var busy = 0;
        foreach (var picture in _pictures.Values)
        {
            if (picture.Cook is { IsCompleted: true }) Finish(picture);
            if (picture.Cook is not null) busy++;
        }

        if (_checked != 0 && Stopwatch.GetElapsedTime(_checked) < CheckFilesEvery) return;
        _checked = Stopwatch.GetTimestamp();
        foreach (var picture in _pictures.Values)
        {
            if (busy >= CooksAtATime) return;
            if (picture.Cook is not null) continue;
            if (WrittenAt(picture.Texture.File) is not { } written)
            {
                picture.Problem = $"{picture.Texture.File} does not exist.";
                continue;
            }

            if (written == picture.Shown) continue;
            picture.Shown = written;
            var texture = picture.Texture;
            picture.Cook = Task.Run(() => Cook(texture));
            busy++;
        }
    }

    /// <summary>Waits until everything shows that can, for tools without frames.</summary>
    public async Task IdleAsync()
    {
        while (true)
        {
            _checked = 0;
            Update();
            var cooks = _pictures.Values.Select(picture => picture.Cook).OfType<Task>().ToArray();
            if (cooks.Length == 0) return;
            await Task.WhenAll(cooks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void Finish(Picture picture)
    {
        var cook = picture.Cook!;
        picture.Cook = null;
        if (cook.IsCompletedSuccessfully)
        {
            picture.Problem = null;
            previews.ShowTexture(cook.Result);
            return;
        }

        var error = cook.Exception!.GetBaseException();
        // Another program may still be writing it.
        if (error is IOException) picture.Shown = null;
        if (picture.Problem == error.Message) return;
        picture.Problem = error.Message;
        logger.LogInformation(error, "Can't show {Texture}", picture.Texture.File);
    }

    private AssetEntry Cook(MaterialTexture texture)
    {
        var blob = new CookSession(blobs).WriteBlob(AssetChannels.Render, 0, TextureCooker.CookFile(texture.File, texture.Kind, Fast));
        return new AssetEntry(texture.Id, AssetType.Texture, Path.GetFileName(texture.File), [blob], []);
    }

    private static DateTime? WrittenAt(string file) => File.Exists(file) ? File.GetLastWriteTimeUtc(file) : null;

    private sealed class Picture
    {
        public required MaterialTexture Texture;

        /// <summary>When the file was written that is shown, or that is being cooked; null if it is neither.</summary>
        public DateTime? Shown;

        public Task<AssetEntry>? Cook;
        public string? Problem;
    }
}
