using System;
using System.Collections.Generic;
using Godot;
using Hooper.Moves;

namespace Hooper.Player;

/// <summary>Applies the authored hesitation rise over the stance that actually entered it.</summary>
public partial class HesitationPose : SkeletonModifier3D
{
    public PlayerController Player { get; set; }
    public AnimationPlayer AnimationPlayer { get; set; }

    private Skeleton3D _skeleton;
    private int[] _parents;
    private int _hips;
    private CrossoverPoseBridge.LimbChain[] _legs;
    private CrossoverPoseBridge _bridge;
    private Clip[] _clips;
    private Quaternion[] _entryRotations;
    private float _entryHipHeight;
    private Transform3D[] _lastFinal;
    private Transform3D[] _entry;
    private Transform3D[] _entryGlobal;
    private PlayerController.AnimationDisplayFrame _previous;
    private (int Epoch, int Resync) _reset;
    private bool _hasDisplay;

    private sealed record Clip(Animation Animation, int HipsPosition, (int Bone, int Track)[] Rotations);

    public override void _Ready()
    {
        _skeleton = GetSkeleton();
        if (_skeleton == null || AnimationPlayer == null || !AnimationPlayer.HasAnimationLibrary("locomotion")) return;
        _hips = _skeleton.FindBone("mixamorig_Hips");
        _legs = new[] { Leg("Left"), Leg("Right") };
        if (_hips < 0 || Array.Exists(_legs, leg => leg.Root < 0 || leg.Middle < 0 || leg.Effector < 0)) return;

        _parents = new int[_skeleton.GetBoneCount()];
        for (int i = 0; i < _parents.Length; i++) _parents[i] = _skeleton.GetBoneParent(i);
        var library = AnimationPlayer.GetAnimationLibrary("locomotion");
        _clips = new[] { LoadClip(library, "hesitationstartup"), LoadClip(library, "hesitationactive"),
            LoadClip(library, "hesitationrecovery") };
        if (Array.Exists(_clips, clip => clip == null || clip.HipsPosition < 0 || clip.Rotations.Length == 0))
            return;
        _entryRotations = new Quaternion[_parents.Length];
        foreach (var (bone, track) in _clips[0].Rotations)
            _entryRotations[bone] = _clips[0].Animation.RotationTrackInterpolate(track, 0).Normalized();
        _entryHipHeight = _clips[0].Animation.PositionTrackInterpolate(_clips[0].HipsPosition, 0).Y;
        _bridge = new CrossoverPoseBridge(_parents, _legs);
        _lastFinal = new Transform3D[_parents.Length];
        CacheFinal();
        // Read the pose actually skinned, including the neutral posture modifiers.
        _skeleton.SkeletonUpdated += CacheFinal;
    }

    public override void _ExitTree()
    {
        if (GodotObject.IsInstanceValid(_skeleton)) _skeleton.SkeletonUpdated -= CacheFinal;
    }

    public override void _ProcessModificationWithDelta(double delta)
    {
        if (_bridge == null || Player == null) return;
        var display = Player.AnimationDisplaySnapshot;
        bool buffered = display.PresentationTick >= 0;
        var reset = buffered ? Player.PivotPresentationReset : default;
        bool discontinuity = _hasDisplay && (buffered != (_previous.PresentationTick >= 0)
            || reset != _reset || (buffered && (display.PresentationTick < _previous.PresentationTick
                || display.PresentationTick - _previous.PresentationTick > 1)));

        bool hesitation = display.MoveId == "hesitation" && display.Phase != MovePhase.Inactive;
        if (discontinuity || !hesitation) _entry = null;
        // A history jump into the middle of the move has no preceding rendered plant.
        // Fall back to the clip for that move instead of carrying feet across the reset.
        if (!discontinuity && _hasDisplay && hesitation && display.Phase == MovePhase.Startup
            && display.FrameInPhase <= 1 && _previous.Phase == MovePhase.Inactive)
        {
            _entry = (Transform3D[])_lastFinal.Clone();
            _entryGlobal = CrossoverPoseBridge.Forward(_parents, _entry);
        }
        _hasDisplay = true;
        _previous = display;
        _reset = reset;
        if (_entry == null) return;

        var data = Hesitation.DefaultFrameData;
        int phase = display.Phase switch { MovePhase.Startup => 0, MovePhase.Active => 1, _ => 2 };
        int frames = phase == 0 ? data.StartupFrames : phase == 1 ? data.ActiveFrames : data.RecoveryFrames;
        float progress = Math.Clamp(display.FrameInPhase / (float)(frames - 1), 0f, 1f);
        if (phase == 0)
        {
            // Owner and observer first display Startup at frame 1. Preserve that
            // plant, then spend the remaining two samples on the authored rise.
            progress = MathF.Sqrt(Math.Clamp((display.FrameInPhase - 1f) / (frames - 2), 0f, 1f));
        }
        float influence = phase == 2 ? 1f - progress * progress : 1f;
        if (influence <= 0f || (phase == 0 && progress == 0f))
        {
            WritePose(_entry);
            return;
        }
        ApplyPose(_clips[phase], progress * _clips[phase].Animation.Length, influence);
    }

    private void ApplyPose(Clip clip, double time, float influence)
    {
        var pose = (Transform3D[])_entry.Clone();
        foreach (var (bone, track) in clip.Rotations)
        {
            Quaternion start = _entryRotations[bone];
            if (start.LengthSquared() == 0f) continue;
            Quaternion current = clip.Animation.RotationTrackInterpolate(track, time).Normalized();
            Quaternion relative = start.Inverse() * current;
            Quaternion blended = PoseRotation(_entry[bone]) * Quaternion.Identity.Slerp(relative, influence);
            pose[bone].Basis = new Basis(blended.Normalized()).Scaled(_entry[bone].Basis.Scale);
        }

        float height = clip.Animation.PositionTrackInterpolate(clip.HipsPosition, time).Y - _entryHipHeight;
        var raisedPose = CrossoverPoseBridge.Forward(_parents, pose);
        int hipParent = _parents[_hips];
        Vector3 up = hipParent < 0 ? Vector3.Up : raisedPose[hipParent].Basis.Inverse() * Vector3.Up;
        pose[_hips].Origin += up * LimitRise(raisedPose, height * influence);
        foreach (var leg in _legs)
        {
            pose = _bridge.PlaceEffector(pose, leg, _entryGlobal[leg.Effector].Origin).Pose;
            var globals = CrossoverPoseBridge.Forward(_parents, pose);
            var local = PoseRotation(globals[leg.Middle]).Inverse() * PoseRotation(_entryGlobal[leg.Effector]);
            pose[leg.Effector].Basis = new Basis(local.Normalized()).Scaled(_entry[leg.Effector].Basis.Scale);
        }

        WritePose(pose);
    }

    private float LimitRise(Transform3D[] pose, float rise)
    {
        // A long incoming stance leaves less leg extension for the stand-up.
        // Reduce the hip rise before IK would have to lift a grounded ankle.
        foreach (var leg in _legs)
        {
            Vector3 thigh = pose[leg.Root].Origin;
            Vector3 knee = pose[leg.Middle].Origin;
            float reach = thigh.DistanceTo(knee) + knee.DistanceTo(pose[leg.Effector].Origin);
            Vector3 offset = thigh - _entryGlobal[leg.Effector].Origin;
            float across = offset.X * offset.X + offset.Z * offset.Z;
            float top = MathF.Sqrt(Math.Max(0f, reach * reach - across));
            rise = Math.Min(rise, Math.Max(0f, top - offset.Y));
        }
        return rise;
    }

    private void WritePose(Transform3D[] pose)
    {
        for (int i = 0; i < pose.Length; i++)
        {
            _skeleton.SetBonePosePosition(i, pose[i].Origin);
            _skeleton.SetBonePoseRotation(i, PoseRotation(pose[i]));
            _skeleton.SetBonePoseScale(i, pose[i].Basis.Scale);
        }
    }

    private CrossoverPoseBridge.LimbChain Leg(string side) => new(
        _skeleton.FindBone("mixamorig_" + side + "UpLeg"),
        _skeleton.FindBone("mixamorig_" + side + "Leg"),
        _skeleton.FindBone("mixamorig_" + side + "Foot"), true);

    private Clip LoadClip(AnimationLibrary library, string name)
    {
        if (!library.HasAnimation(name)) return null;
        Animation animation = library.GetAnimation(name);
        int hips = -1;
        var rotations = new List<(int Bone, int Track)>();
        for (int track = 0; track < animation.GetTrackCount(); track++)
        {
            string[] path = animation.TrackGetPath(track).ToString().Split(':');
            if (path.Length < 2) continue;
            int bone = _skeleton.FindBone(path[1]);
            if (bone == _hips && animation.TrackGetType(track) == Animation.TrackType.Position3D) hips = track;
            if (bone >= 0 && animation.TrackGetType(track) == Animation.TrackType.Rotation3D && !IsLeg(bone))
                rotations.Add((bone, track));
        }
        return new Clip(animation, hips, rotations.ToArray());
    }

    private bool IsLeg(int bone)
    {
        for (int ancestor = bone; ancestor >= 0; ancestor = _parents[ancestor])
            if (ancestor == _legs[0].Root || ancestor == _legs[1].Root) return true;
        return false;
    }

    private void CacheFinal()
    {
        if (Player == null || Player.AnimationDisplaySnapshot.Phase != MovePhase.Inactive) return;
        for (int i = 0; i < _lastFinal.Length; i++) _lastFinal[i] = _skeleton.GetBonePose(i);
    }

    private static Quaternion PoseRotation(Transform3D transform) =>
        transform.Basis.Orthonormalized().GetRotationQuaternion().Normalized();
}
