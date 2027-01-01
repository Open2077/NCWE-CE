// SPDX-License-Identifier: GPL-3.0-only
// What an earlier picture of the scene says is out of sight.
// The depth of a drawn view, as tiles that each hold the farthest and the nearest thing seen in them. An object is hidden when all it
// could cover in that view shows something nearer: behind a wall, in the next room, on the floor above.
// The view may have moved since. A step sideways uncovers what was behind an edge, the more so the nearer the edge: the object's
// place is widened by a share of the angle the step makes at the nearest thing around it. What was outside the picture is never hidden.
using System;
using System.Numerics;

namespace NCWE.Core;

public sealed class DepthTiles
{
	// Something has to be this much behind what is seen, in metres and as a share of its distance: what lies on a surface is not behind it.
	private const float Behind = 0.03f, BehindShare = 0.003f;

	// The share of the angle: at 0.7 no pixel was lost in the rooms of the tests after steps of 5 to 45 cm, at 0.5 a few, at 0.35 hundreds;
	// at 1 half as much is skipped.
	private const float Widening = 0.7f;

	// The levels: the tiles, then tiles of two by two of the level before, down to one.
	private float[][] _far = [], _near = [];

	private int[] _width = [], _height = [];

	private int _levels;

	private Matrix4x4 _viewProjection;

	private Vector3 _origin, _eye;

	// The picture's size and a pixel's, in tiles; and the tiles an angle of one covers at its middle.
	private float _across, _down, _pixel, _focal;

	public Vector3 Eye => _eye;

	// The tiles of a picture of width x height pixels, tile pixels a side; texels holds each tile's least and greatest depth (reversed: 0 is
	// the farthest), row by row. eye: where it was seen from, as the objects' bounds are given.
	public void Load(ReadOnlySpan<Vector2> texels, int width, int height, int tile, in CameraFrame frame, Vector3 eye)
	{
		int w = (width + tile - 1) / tile, h = (height + tile - 1) / tile;
		ArgumentOutOfRangeException.ThrowIfLessThan(texels.Length, w * h);
		Size(w, h);
		// A depth d is P33 + P43/distance, with the sign of the projection: back to the distance along the view.
		float a = frame.Projection.M33, b = frame.Projection.M43;
		float Distance(float depth) => depth + a is > 0 and var d ? b / d : float.PositiveInfinity;
		float[] far = _far[0], near = _near[0];
		for (int i = 0; i < w * h; i++)
		{
			far[i] = Distance(texels[i].X);
			near[i] = Distance(texels[i].Y);
		}
		for (int level = 1; level < _levels; level++)
		{
			int from = _width[level - 1], rows = _height[level - 1], wide = _width[level];
			for (int y = 0; y < _height[level]; y++)
			{
				int y0 = y * 2 * from, y1 = Math.Min(y * 2 + 1, rows - 1) * from;
				for (int x = 0; x < wide; x++)
				{
					int x0 = x * 2, x1 = Math.Min(x0 + 1, from - 1);
					_far[level][y * wide + x] = Math.Max(Math.Max(_far[level - 1][y0 + x0], _far[level - 1][y0 + x1]), Math.Max(_far[level - 1][y1 + x0], _far[level - 1][y1 + x1]));
					_near[level][y * wide + x] = Math.Min(Math.Min(_near[level - 1][y0 + x0], _near[level - 1][y0 + x1]), Math.Min(_near[level - 1][y1 + x0], _near[level - 1][y1 + x1]));
				}
			}
		}
		_viewProjection = frame.ViewProjection;
		_origin = frame.Origin;
		_eye = eye;
		_across = width / (float)tile;
		_down = height / (float)tile;
		_pixel = 1f / tile;
		_focal = 0.5f * Math.Max(_across * Math.Abs(frame.Projection.M11), _down * Math.Abs(frame.Projection.M22));
	}

	private void Size(int w, int h)
	{
		if (_levels > 0 && _width[0] == w && _height[0] == h)
		{
			return;
		}
		_levels = 1;
		for (int most = Math.Max(w, h); most > 1; most = (most + 1) / 2)
		{
			_levels++;
		}
		(_far, _near, _width, _height) = (new float[_levels][], new float[_levels][], new int[_levels], new int[_levels]);
		for (int level = 0; level < _levels; level++, w = (w + 1) / 2, h = (h + 1) / 2)
		{
			(_width[level], _height[level]) = (w, h);
			(_far[level], _near[level]) = (new float[w * h], new float[w * h]);
		}
	}

	// Whether a box cannot be seen from eye. Safe on any thread while nothing is loaded.
	public bool Hides(in InstanceBounds box, Vector3 eye)
	{
		if (_levels == 0)
		{
			return false;
		}
		Matrix4x4 m = _viewProjection;
		Vector3 c = box.Center - _origin, e = box.Extents;
		Vector4 middle = Vector4.Transform(new Vector4(c, 1f), m);
		Vector4 x = new Vector4(m.M11, m.M12, m.M13, m.M14) * e.X, y = new Vector4(m.M21, m.M22, m.M23, m.M24) * e.Y, z = new Vector4(m.M31, m.M32, m.M33, m.M34) * e.Z;
		float nearest = middle.W - Math.Abs(x.W) - Math.Abs(y.W) - Math.Abs(z.W);
		if (!(nearest > 0.05f))
		{
			return false;
		}
		Vector2 min = new(float.MaxValue), max = new(float.MinValue);
		for (int corner = 0; corner < 8; corner++)
		{
			Vector4 p = middle + ((corner & 1) == 0 ? x : -x) + ((corner & 2) == 0 ? y : -y) + ((corner & 4) == 0 ? z : -z);
			Vector2 at = new Vector2(p.X, p.Y) / p.W;
			min = Vector2.Min(min, at);
			max = Vector2.Max(max, at);
		}
		float left = (min.X * 0.5f + 0.5f) * _across - _pixel, right = (max.X * 0.5f + 0.5f) * _across + _pixel;
		float top = (0.5f - max.Y * 0.5f) * _down - _pixel, bottom = (0.5f - min.Y * 0.5f) * _down + _pixel;
		// Partly outside the picture (or not a number): nothing is known of it.
		if (!(left >= 0f && top >= 0f && right <= _across && bottom <= _down))
		{
			return false;
		}
		var (far, near) = Seen(left, top, right, bottom);
		if (far + Behind + far * BehindShare >= nearest)
		{
			return false;
		}
		float step = Vector3.Distance(eye, _eye);
		if (step < 1e-4f)
		{
			return true;
		}
		// Widened, and once more when something nearer yet is in what that added.
		for (int pass = 0; pass < 2; pass++)
		{
			float wide = Widening * step * _focal / Math.Max(near, 0.02f);
			float l = left - wide, t = top - wide, r = right + wide, b = bottom + wide;
			if (!(l >= 0f && t >= 0f && r <= _across && b <= _down))
			{
				return false;
			}
			float before = near;
			(far, near) = Seen(l, t, r, b);
			if (far + Behind + far * BehindShare + step >= nearest)
			{
				return false;
			}
			if (near >= before * 0.99f)
			{
				return true;
			}
		}
		return false;
	}

	// The farthest and the nearest thing seen in a part of the picture, by the level that covers it in a few tiles.
	private (float Far, float Near) Seen(float left, float top, float right, float bottom)
	{
		int x0 = (int)left, y0 = (int)top, x1 = Math.Min((int)right, _width[0] - 1), y1 = Math.Min((int)bottom, _height[0] - 1), level = 0;
		while (Math.Max((x1 >> level) - (x0 >> level), (y1 >> level) - (y0 >> level)) > 4)
		{
			level++;
		}
		float far = 0f, near = float.PositiveInfinity;
		float[] fars = _far[level], nears = _near[level];
		int wide = _width[level];
		for (int y = y0 >> level; y <= y1 >> level; y++)
		{
			for (int x = x0 >> level; x <= x1 >> level; x++)
			{
				far = Math.Max(far, fars[y * wide + x]);
				near = Math.Min(near, nears[y * wide + x]);
			}
		}
		return (far, near);
	}
}
