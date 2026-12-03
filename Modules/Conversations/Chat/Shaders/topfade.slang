// Fades the transcript's own pixels out toward its top edge, so rows scrolling out melt away over any panel color, opacity or backdrop
// instead of passing under a painted band. The fade's length is in pixels, measured against the element's height from the derivatives.
// Parameter 0: x = fade length in pixels.
#include "goo_effect.slang"

float4 gooEffect(float2 uv, float4 source, float4 backdrop)
{
    // One pixel's step down in uv: the element is 1 / ddy tall in pixels.
    float down = max(abs(ddy(uv.y)), 1e-6);
    float fade = saturate(uv.y / (max(gooParameter(0).x, 1.0) * down));
    fade = fade * fade * (3.0 - 2.0 * fade);
    // Colors are premultiplied, so the whole pixel scales.
    return source * fade;
}
