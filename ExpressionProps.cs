using System.IO;
using System.Numerics;
using System.Windows.Media.Media3D;
using SkyModel.Core.Models;
using SkyModel.Core.Parsing;
using AvatarModel = HelixToolkit.Wpf.SharpDX.MeshGeometryModel3D;

namespace SkyCharacterStudio;

public partial class MainWindow
{
    // Attachments registered alongside motions, outside the wardrobe catalog.
    // These are in authored model space. Back-slot offsets use different units.
    private sealed record HandProp(string Mesh, string Palette, string Bone, Vector3 Offset, float Scale = 1);
    private sealed record PropAsset(OutfitPreviewPart Part, IReadOnlyList<SkyAnimationClip> Clips);
    private sealed record HandBinding(HandProp Spec, PropAsset Asset, AvatarModel Model, SkyAnimationClip? Motion,
        Dictionary<string, int>? Bones);

    private readonly Dictionary<string, PropAsset> _handAssets = new();
    private readonly List<HandBinding> _handBindings = [];
    private GameAvatarShaderProgram? _handShader;

    private static HandProp[] HandProps(string clip)
    {
        if (clip.StartsWith("readingEmote", StringComparison.OrdinalIgnoreCase))
        {
            bool second = clip.EndsWith("Lv2", StringComparison.OrdinalIgnoreCase);
            return [new("Prop_AP24EmoteBook", "CharRampS13", second ? "L_handAUX" : "R_handAUX",
                new(.035f, 0, second ? .2f : .3f))];
        }
        if (clip.StartsWith("writeEmote", StringComparison.OrdinalIgnoreCase))
            return [new("Prop_AP30EmoteNotepad", "CharRampAvatar", "L_handAUX", new(.055f, 0, .15f)),
                    new("Prop_AP30Quill", "CharRampS30", "R_handAUX", new(.08f, 0, .15f))];
        if (clip.StartsWith("flagEmote", StringComparison.OrdinalIgnoreCase))
            return [new("Prop_AP28EmoteFlag", "CharRampEvents", "R_handAUX", new(.08f, 0, .1f), .82f),
                    new("Prop_AP28EmoteFlag", "CharRampEvents", "L_handAUX", new(.08f, 0, .1f), .82f)];
        return [];
    }

    private PropAsset ReadHandAsset(HandProp spec)
    {
        if (_handAssets.TryGetValue(spec.Mesh, out var cached)) return cached;
        var folder = Path.Combine(_viewModel.InstallPath, "data", "assets", "initial", "Data", "Meshes", "Bin");
        var file = Directory.EnumerateFiles(folder, spec.Mesh + "_*.mesh").FirstOrDefault()
            ?? throw new FileNotFoundException(spec.Mesh);
        var mesh = TgcMeshReader.ReadWithAnimation(file, out var pack);
        var def = new OutfitDefinition
        {
            Name = spec.Mesh, Mesh = spec.Mesh, Type = "prop", Shader = "Avatar", DiffuseTexture = spec.Palette
        };
        var part = new OutfitPreviewPart(new WardrobeEntry(def, file), mesh);
        var asset = new PropAsset(part, mesh.EmbeddedSkeleton is null ? [] :
            SkyAnimationReader.ReadPack(pack, Path.Combine(folder, "AnimationList.dat")));
        return _handAssets[spec.Mesh] = asset;
    }

    private void ClearHandProps()
    {
        foreach (var binding in _handBindings)
        {
            GameShaderMeshVisual.Children.Remove(binding.Model);
            _avatarMaterials.RemoveAll(entry => ReferenceEquals(entry.Part, binding.Asset.Part));
        }
        _handBindings.Clear();
    }

    private void SetHandProps()
    {
        ClearHandProps();
        if (_phase is null || _handShader is null) return;
        try
        {
            foreach (var spec in HandProps(_phase.Name))
            {
                var asset = ReadHandAsset(spec);
                var part = asset.Part;
                var textures = GameAvatarTextureLoader.LoadForItem(part.Item);
                if (!textures.ContainsKey("u_diffuse1Tex")) throw new FileNotFoundException(spec.Palette);
                // The book contains a single 440-frame take. Its six indexed
                // subranges coincide with the two sets of Enter/Loop/End on the kid.
                var motion = asset.Clips.FirstOrDefault(c =>
                    c.StartFrame <= _phase.Start - 1 && c.EndFrame >= _phase.End - 1);
                if (part.MeshData.IsAnimated && motion is null) throw new InvalidDataException(_phase.Name);
                var bones = motion?.Bones.Select((b, i) => (b.Name, i)).ToDictionary(x => x.Name, x => x.i);
                var core = new GameAvatarMaterialCore(_handShader, BuildAvatarShaderValues(part),
                    BuildAvatarShaderMatrices(), textures, part.Item.Definition);
                var geometry = GameAvatarGeometryAdapter.Create(part.MeshData);
                geometry.IsDynamic = true;
                var model = new AvatarModel
                {
                    Geometry = geometry, Material = new GameAvatarMaterial(core),
                    EnableViewFrustumCheck = false, IsThrowingShadow = false
                };
                _handBindings.Add(new HandBinding(spec, asset, model, motion, bones));
                _avatarMaterials.Add((part, core));
                GameShaderMeshVisual.Children.Add(model);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            ClearHandProps();
            ExpressionInfo.Text = Local("Нет реквизита · ", "Prop unavailable · ") + ex.Message;
        }
    }

    private void PoseHandProps(int frame, Dictionary<string, int> bones, Matrix4x4[] world)
    {
        foreach (var binding in _handBindings)
        {
            var spec = binding.Spec;
            if (!bones.TryGetValue(spec.Bone, out int index) ||
                !Matrix4x4.Decompose(world[index], out _, out var rotation, out var position))
            {
                binding.Model.IsRendering = false;
                continue;
            }
            binding.Model.IsRendering = true;
            var flip = Matrix4x4.CreateScale(-1, 1, -1);
            // Geometry already has the preview basis. Convert back to authored
            // space before attaching and apply that basis once to the whole rig.
            var transform = flip * Matrix4x4.CreateScale(spec.Scale) * Matrix4x4.CreateTranslation(spec.Offset)
                * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position) * flip;
            var attachment = new MatrixTransform3D(ToWpfMatrix(transform));
            var mesh = binding.Asset.Part.MeshData;
            Point3DCollection? positions = null;
            if (binding.Motion is { } motion && binding.Bones is { } propBones)
            {
                var localFrame = Math.Clamp(_phase!.Start - 1 - motion.StartFrame + frame, 0, motion.FrameCount - 1);
                var propWorld = SkyMeshPose.BuildWorld(motion.Bones, motion.Frames[localFrame]);
                positions = SkyMeshPose.SkinPositions(mesh, propBones, propWorld);
            }
            GameAvatarGeometryAdapter.UpdatePose((HelixToolkit.SharpDX.MeshGeometry3D)binding.Model.Geometry!,
                mesh, _chibi?.Apply(attachment, "prop") ?? attachment, positions);
        }
    }
}
