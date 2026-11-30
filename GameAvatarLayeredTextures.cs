using System.IO;
using HelixToolkit.SharpDX.Utilities;
using SharpDX.Direct3D11;

namespace SkyCharacterStudio;

/// <summary>Resolves authored item textures and explicitly provided scene textures for a layered mesh.</summary>
internal sealed class GameAvatarLayeredTextures : IDisposable
{
    private readonly List<ShaderResourceViewProxy> _owned = [];
    private SamplerState? _wingEffectSampler;
    public IReadOnlyDictionary<(bool Vertex, int Slot), ShaderResourceView?> Views { get; }
    public IReadOnlyDictionary<(bool Vertex, int Slot), SamplerState> SamplerOverrides { get; }

    public GameAvatarLayeredTextures(Device device, GameAvatarShaderProgram program, WardrobeEntry item,
        IReadOnlyDictionary<string, ShaderResourceView> sceneTextures)
    {
        var authored = GameAvatarTextureLoader.LoadAuthoredForItem(item);
        var views = new Dictionary<(bool Vertex, int Slot), ShaderResourceView?>();
        var samplerOverrides = new Dictionary<(bool Vertex, int Slot), SamplerState>();
        try
        {
            foreach (var binding in program.Bindings)
            {
                if (!binding.ResourceType.Contains("texture", StringComparison.OrdinalIgnoreCase)) continue;
                var key = (binding.Stage == "Vertex", binding.Slot);
                if (authored.TryGetValue(binding.Name, out var texture))
                {
                    var proxy = new ShaderResourceViewProxy(device);
                    _owned.Add(proxy);
                    proxy.CreateView(texture, enableAutoGenMipMap: false);
                    views.Add(key, proxy.TextureView ?? throw new InvalidDataException($"Unable to upload {binding.Name}."));
                    if (item.Definition.Type == "wing"
                        && GameAvatarTextureLoader.GetWingEffectSampler(binding.Name) is { } descriptor)
                    {
                        _wingEffectSampler ??= new SamplerState(device, descriptor);
                        samplerOverrides.Add(key, _wingEffectSampler);
                    }
                }
                else if (sceneTextures.TryGetValue(binding.Name, out var view))
                {
                    views.Add(key, view);
                }
                else if (program.ShaderGroup == "BlendedDepth" && binding.Name is ("u_opaqueColor" or "u_opaqueDepth"))
                {
                    // The active layered frame supplies these from its opaque pass.
                    views.Add(key, null);
                }
                else
                {
                    throw new InvalidDataException($"Missing {program.ShaderName} texture {binding.Stage} t{binding.Slot} ({binding.Name}).");
                }
            }
            Views = views;
            SamplerOverrides = samplerOverrides;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
            _owned[i].Dispose();
        _owned.Clear();
        _wingEffectSampler?.Dispose();
        _wingEffectSampler = null;
    }
}
