// SPDX-License-Identifier: GPL-3.0-only
// Whether any particle shows in the 3D view.
// The effects within reach go on wherever the camera looks: the smoke of the next street, behind two walls, had the still view
// (StillFrames.cs) drawn whole at every frame. Particles count as movement only when one of their emitters is in the picture:
// inside the view and not behind what the last frame drew (the depth tiles of OutOfSight.cs).
// The box around an emitter's particles is the one their vertex stage can reach (ParticleVS in ParticleRendering.cs); particles
// of meshes and those over the whole screen always count.
using System;
using System.Numerics;
using NCWE.Core;
using NCWE.Core.Fx;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	private bool ParticlesSeen(CameraFrame frame)
	{
		if (!ShowParticles)
		{
			return false;
		}
		var frustum = new ViewFrustum(frame.ViewProjection);
		DepthTiles? tiles = SightUsed && _sight == SightOf(frame) ? _sightTiles : null;
		foreach (ParticleBatch batch in Particles)
		{
			if (batch.Count == 0 || !batch.Emitter.Drawable)
			{
				continue;
			}
			if (batch.Emitter.Drawer is FxDrawer.Mesh or FxDrawer.Screen)
			{
				return true;
			}
			InstanceBounds box = Reach(batch);
			if (frustum.Intersects(box, frame.Origin) && (tiles is null || !tiles.Hides(box, tiles.Eye)))
			{
				return true;
			}
		}
		return false;
	}

	// The box (view space, absolute) that holds all an emitter draws this frame.
	public static InstanceBounds Reach(ParticleBatch batch)
	{
		bool ribbon = batch.Emitter.Drawer is FxDrawer.Trail or FxDrawer.FacingTrail or FxDrawer.Beam or FxDrawer.FacingBeam;
		Vector3 min = new(float.MaxValue), max = new(float.MinValue);
		foreach (ref readonly ParticleInstance p in batch.Instances.AsSpan(0, batch.Count))
		{
			Vector2 size = Vector2.Abs(p.Size);
			float reach = ribbon ? Math.Max(size.X, size.Y) : size.X + size.Y * (Math.Max(1f, p.Stretch) + Math.Abs(p.Pivot));
			Vector3 end = ribbon ? p.Position + p.Axis : p.Position;
			min = Vector3.Min(min, Vector3.Min(p.Position, end) - new Vector3(reach));
			max = Vector3.Max(max, Vector3.Max(p.Position, end) + new Vector3(reach));
		}
		return new InstanceBounds((min + max) * 0.5f, (max - min) * 0.5f);
	}
}
