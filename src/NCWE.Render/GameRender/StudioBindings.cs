// SPDX-License-Identifier: GPL-3.0-only
// The shader resources Studio's pixel stages read, bound wherever the preview lights (t3) are: the world,
// the puppets, the particles, the material sphere and each deferred context of the parallel draw.
// t108, t109 reflection probes; t110, t111 the kept frame (screen reflections); t112 ambient occlusion;
// t113, t114 global illumination; t116, t117 sky maps; t118 the sun's shadow map; t119, t120 light channel
// volumes; t121 light shadow cubes; t122 to t124 the light grid; t125 the grading LUT; t126 the Studio values (StudioParams);
// t127 the light shapes. Samplers: s6 the LUT, s7 shadow comparison, s9 reflections. A resource not made yet
// binds null, which the shaders read as off.
using Vortice.Direct3D11;

namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	private void BindStudioResources(ID3D11DeviceContext context)
	{
		context.PSSetShaderResource(120u, _channelView);
		context.PSSetShaderResource(119u, _channelPointView);
		context.PSSetShaderResource(108u, _probeView);
		context.PSSetShaderResource(109u, _probeBufferView);
		context.PSSetShaderResource(110u, _ssrColorView);
		context.PSSetShaderResource(111u, _ssrDepthView);
		context.PSSetShaderResource(112u, _aoView);
		context.PSSetShaderResource(113u, _giTexBound);
		context.PSSetShaderResource(114u, _giInfoBound);
		context.PSSetShaderResource(115u, _ambientView);
		context.PSSetSampler(9u, _reflectSampler);
		context.PSSetShaderResource(121u, _shadowView);
		context.PSSetSampler(7u, _shadowSampler);
		context.PSSetShaderResource(122u, _gridCellView);
		context.PSSetShaderResource(123u, _gridParamView);
		context.PSSetShaderResource(124u, _gridIndexView);
		context.PSSetShaderResource(126u, _studioParamView);
		context.PSSetShaderResource(125u, _gradeView);
		context.PSSetSampler(6u, _gradeSampler);
		context.PSSetShaderResource(118u, _sunView);
		context.PSSetShaderResource(117u, _skyView);
		context.PSSetShaderResource(116u, _skyBufferView);
		context.PSSetShaderResource(127u, _lightShapeView);
	}
}
