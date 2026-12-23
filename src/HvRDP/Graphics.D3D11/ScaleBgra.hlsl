// fxc /T ps_4_0 /E main /O3 /Qstrip_reflect /Qstrip_debug /Fo ScaleBgra.cso ScaleBgra.hlsl
// Source and destination use the same integer pixel centers as the CPU path.
Texture2D<float4> sourceTexture : register(t0);
cbuffer Params : register(b0)
{
    uint4 destination;
    uint2 outputSize;
    uint2 sourceSize;
};

float4 main(float4 position : SV_Position) : SV_Target
{
    uint2 offset = uint2(position.xy) - destination.xy;
    uint2 size = destination.zw - destination.xy;
    uint2 source = ((2 * offset + 1) * sourceSize) / (2 * size);
    return sourceTexture.Load(int3(source, 0));
}
