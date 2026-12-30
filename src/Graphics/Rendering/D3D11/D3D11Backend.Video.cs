using HvRDP.Codecs;

namespace HvRDP.Graphics;

internal sealed unsafe partial class D3D11Backend
{
    private void VerifyDecodeResult(DxgiVideoMftDecoder decoder, int dec, ushort codecId, GfxSurface surface)
    {
        if (dec < 0)
        {
            IHvRdpDiagnosticSink.Report(
                _diagnostics,
                HvRdpDiagnosticKind.VideoDecoderFailed,
                HvRdpDiagnosticSeverity.Warning,
                state: codecId,
                value: ((long)surface.Width << 32) | (uint)surface.Height,
                hresult: decoder.FirstFailureHResult ?? unchecked((int)0x80004005));
        }
        decoder.CheckDecodeResult(dec);
    }

    internal void DecodeAvc420(GfxSurface s, ReadOnlySpan<HvRdpRect> regionRects, ReadOnlySpan<byte> annexB)
    {
        // AVC420 复用主纹理，后续单独的辅助更新不能再引用上一幅 AVC444 主图。
        s.SharedV1Stream = null;
        s.MainDecoder ??= new DxgiVideoMftDecoder();
        int dec = s.MainDecoder.DecodeH264ToNv12(_dev, _ctx, _dxgiMgr, ref s.MainNv12, (uint)s.Width, (uint)s.Height, annexB);
        VerifyDecodeResult(s.MainDecoder, dec, RdpgfxCodecIds.Avc420, s);
        if (dec > 0 && s.MainNv12.SrvY != null && s.MainNv12.SrvUV != null && !regionRects.IsEmpty)
        {
            void** srvs = stackalloc void*[2] { s.MainNv12.SrvY, s.MainNv12.SrvUV };
            void* rtv = s.RtvBgra;
            int mw = Math.Min(s.Width, (int)(s.MainNv12.VisibleWidth != 0 ? s.MainNv12.VisibleWidth : s.MainNv12.Width));
            int mh = Math.Min(s.Height, (int)(s.MainNv12.VisibleHeight != 0 ? s.MainNv12.VisibleHeight : s.MainNv12.Height));

            DrawShaderBegin(_psAvc420, 1, &rtv, 2, srvs, (uint)s.Width, (uint)s.Height);
            try
            {
                BindSampling((uint)s.Width, (uint)s.Height, 0, 0);
                for (int i = 0; i < regionRects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(regionRects[i].Left, regionRects[i].Top, regionRects[i].Right, regionRects[i].Bottom, mw, mh, out HvRdpRect cr))
                        continue;

                    TextureWriting?.Invoke(s);
                    DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
                    s.MarkGpuAhead(cr);
                    s.RecordDirty(cr);
                }
            }
            finally
            {
                DrawShaderEnd();
            }
        }
    }

    internal bool DecodeHevc420(GfxSurface s, ReadOnlySpan<HvRdpRect> regionRects, ReadOnlySpan<byte> annexB,
        ReadOnlySpan<byte> nalLengths = default)
    {
        bool painted = false;
        s.HevcDecoder ??= new DxgiVideoMftDecoder();
        int dec = s.HevcDecoder.DecodeHevcToNv12(_dev, _ctx, _dxgiMgr, ref s.HevcNv12, (uint)s.Width, (uint)s.Height, annexB, nalLengths);
        VerifyDecodeResult(s.HevcDecoder, dec, RdpgfxCodecIds.Hevc420, s);
        if (dec > 0 && s.HevcNv12.SrvY != null && s.HevcNv12.SrvUV != null && !regionRects.IsEmpty)
        {
            void** srvs = stackalloc void*[2] { s.HevcNv12.SrvY, s.HevcNv12.SrvUV };
            void* rtv = s.RtvBgra;
            int mw = Math.Min(s.Width, (int)(s.HevcNv12.VisibleWidth != 0 ? s.HevcNv12.VisibleWidth : s.HevcNv12.Width));
            int mh = Math.Min(s.Height, (int)(s.HevcNv12.VisibleHeight != 0 ? s.HevcNv12.VisibleHeight : s.HevcNv12.Height));

            DrawShaderBegin(_psAvc420, 1, &rtv, 2, srvs, (uint)s.Width, (uint)s.Height);
            try
            {
                // 共用 420 着色器。HEVC 保留原来的整数截断，AVC 使用最近整数。
                BindSampling((uint)s.Width, (uint)s.Height, 0, 1);
                for (int i = 0; i < regionRects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(regionRects[i].Left, regionRects[i].Top, regionRects[i].Right, regionRects[i].Bottom, mw, mh, out HvRdpRect cr))
                        continue;

                    TextureWriting?.Invoke(s);
                    DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
                    s.MarkGpuAhead(cr);
                    painted = true;
                    s.RecordDirty(cr);
                }
            }
            finally
            {
                DrawShaderEnd();
            }
        }
        return painted;
    }

    // 仅保留旧字节扫描入口，解码器选择不再检查首个 NAL。
    internal static bool ContinuesPrimarySequence(ReadOnlySpan<byte> payload)
    {
        while (payload.Length >= 5)
        {
            int offset = payload.IndexOf("\0\0\x01"u8);
            if (offset < 0 || offset > payload.Length - 5)
                return false;
            byte header = payload[offset + 3];
            if ((header & 0x80) != 0)
                return false;
            int kind = header & 31;
            if (kind is not (6 or 9))
                return kind == 1;
            payload = payload[(offset + 4)..];
        }
        return false;
    }

    // 旧管线的兼容入口。两个版本都在同一表面上使用一条有序的 H.264 序列。
    internal static bool SharedAuxiliary(ref bool? shared, bool isV2, bool hasMain, ReadOnlySpan<byte> stream)
    {
        shared = true;
        return true;
    }

    internal static uint AuxiliaryWidth(uint surfaceWidth, uint textureWidth) =>
        AuxiliaryWidth(surfaceWidth, textureWidth, isV2: false);

    internal static uint AuxiliaryWidth(uint surfaceWidth, uint textureWidth, bool isV2)
    {
        uint mask = isV2 ? 31u : 15u;
        return Math.Min((surfaceWidth + mask) & ~mask, textureWidth);
    }

    internal void DecodeAvc444(GfxSurface s, bool isV2, byte lc,
        ReadOnlySpan<HvRdpRect> rects0, ReadOnlySpan<byte> stream0,
        ReadOnlySpan<HvRdpRect> rects1, ReadOnlySpan<byte> stream1)
    {
        bool dual = lc is 0 or 3;
        bool sendMain = (dual || lc == 1) && !stream0.IsEmpty;
        ReadOnlySpan<byte> auxiliary = dual ? stream1 : stream0;
        bool sendAux = (dual || lc == 2) && !auxiliary.IsEmpty;
        if (!sendMain && !sendAux) return;

        ushort codec = isV2 ? RdpgfxCodecIds.Avc444V2 : RdpgfxCodecIds.Avc444;
        if (s.RtvBgra == null || (EnableYuv444DiagnosticTargets && !EnsureSurfaceYuv444Locked(s)))
        {
            // 创建接口只返回布尔值。保留实际设备错误，不伪造创建纹理的 HRESULT。
            int status = DeviceStatus;
            IHvRdpDiagnosticSink.Report(_diagnostics, HvRdpDiagnosticKind.VideoDecoderFailed,
                HvRdpDiagnosticSeverity.Warning, state: codec,
                value: ((long)s.Width << 32) | (uint)s.Height, hresult: status);
            var failure = new DxgiVideoMftDecoder.VideoDecodeFailure(status < 0 ? status : null, VideoCodecMask.H264);
            throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "Unable to create AVC444 render targets.", failure);
        }

        // 辅流可以先到。只共享解码历史，输出必须各自持有独立 NV12。
        var decoder = s.MainDecoder ??= new DxgiVideoMftDecoder();
        uint codedWidth = AuxiliaryWidth((uint)s.Width, uint.MaxValue, isV2);
        // 兼容字段记录可供辅流使用的主图版本。true 为 v1，false 为 v2，null 为无主图。
        // 即使解码器仍持有参考帧，跨版本或主图未出帧也不能沿用之前的输出。
        ref bool? mainIsV1 = ref s.SharedV1Stream;
        bool isV1 = !isV2;
        if (sendMain || mainIsV1 != isV1)
            mainIsV1 = null;

        if (sendMain)
        {
            int result = decoder.DecodeH264ToNv12(_dev, _ctx, _dxgiMgr, ref s.MainNv12, codedWidth, (uint)s.Height, stream0);
            VerifyDecodeResult(decoder, result, codec, s);
            if (result > 0 && HasPlanes(in s.MainNv12))
                mainIsV1 = isV1;
        }

        bool haveAux = false;
        if (sendAux)
        {
            int result = decoder.DecodeH264ToNv12(_dev, _ctx, _dxgiMgr, ref s.AuxNv12, codedWidth, (uint)s.Height, auxiliary);
            VerifyDecodeResult(decoder, result, codec, s);
            haveAux = result > 0 && HasPlanes(in s.AuxNv12);
        }

        if (!mainIsV1.HasValue || !HasPlanes(in s.MainNv12)) return;

        uint width = Math.Min((uint)s.Width, s.MainNv12.VisibleWidth != 0 ? s.MainNv12.VisibleWidth : s.MainNv12.Width);
        uint height = Math.Min((uint)s.Height, s.MainNv12.VisibleHeight != 0 ? s.MainNv12.VisibleHeight : s.MainNv12.Height);
        ReadOnlySpan<HvRdpRect> auxRects = dual ? rects1 : rects0;
        if (!haveAux || auxRects.IsEmpty)
        {
            if (sendMain) DrawAvc444Bgra(s, rects0, width, height, 0, Avc444Pass.Main);
            return;
        }

        uint alignedWidth = AuxiliaryWidth((uint)s.Width, s.AuxNv12.Width, isV2);
        uint aw = Math.Min(width, s.AuxNv12.VisibleWidth != 0 ? s.AuxNv12.VisibleWidth : s.AuxNv12.Width);
        uint ah = Math.Min(height, s.AuxNv12.VisibleHeight != 0 ? s.AuxNv12.VisibleHeight : s.AuxNv12.Height);
        var pass = isV2 ? Avc444Pass.V2 : lc == 3 ? Avc444Pass.FixedV1 : Avc444Pass.V1;
        // v2 的 UV 左右两区和固定质量 v1 的 V 按四列分组。短纹理不得跨组读取。
        if (isV2)
            aw = Math.Min(aw, alignedWidth & ~3u);
        else if (pass == Avc444Pass.FixedV1)
            aw = Math.Min(aw, Math.Min(s.MainNv12.Width, s.AuxNv12.Width) & ~3u);

        // 两路矩形和裁剪范围完全相同时只需合成一次。否则先画主图，再精确覆盖辅助区。
        if (sendMain && (aw != width || ah != height || !rects0.SequenceEqual(auxRects)))
            DrawAvc444Bgra(s, rects0, width, height, 0, Avc444Pass.Main);
        DrawAvc444Bgra(s, auxRects, aw, ah, alignedWidth, pass);
    }

    private static bool HasPlanes(in Nv12GpuTexture texture) =>
        texture.SrvY != null && texture.SrvUV != null && texture.Width != 0 && texture.Height != 0;

    private enum Avc444Pass : uint { Main, V1, V2, FixedV1 }

    // Production samples NV12 directly. Only diagnostic draws export the three R8 planes.
    private void DrawAvc444Bgra(GfxSurface s, ReadOnlySpan<HvRdpRect> rects,
        uint width, uint height, uint alignedWidth, Avc444Pass pass)
    {
        if (rects.IsEmpty || width == 0 || height == 0) return;
        void** targets = stackalloc void*[4] { s.RtvBgra, s.RtvY444, s.RtvU444, s.RtvV444 };
        void** inputs = stackalloc void*[4] { s.MainNv12.SrvY, s.MainNv12.SrvUV, s.AuxNv12.SrvY, s.AuxNv12.SrvUV };
        uint surfaceWidth = (uint)s.Width, surfaceHeight = (uint)s.Height;
        bool diagnostic = EnableYuv444DiagnosticTargets;
        DrawShaderBegin(diagnostic ? _psAvc444Diagnostic : _psAvc444ToBgra, diagnostic ? 4u : 1u,
            targets, pass == Avc444Pass.Main ? 2u : 4u, inputs, surfaceWidth, surfaceHeight);
        try
        {
            BindSampling(width, height, alignedWidth, (uint)pass, pass == Avc444Pass.Main ? 0 : s.AuxNv12.Height);
            foreach (var rect in rects)
            {
                if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, (int)width, (int)height, out var clipped))
                    continue;
                TextureWriting?.Invoke(s);
                DrawShaderQuad(clipped, surfaceWidth, surfaceHeight, 0, 0);
                s.MarkGpuAhead(clipped);
                s.RecordDirty(clipped);
            }
        }
        finally
        {
            DrawShaderEnd();
        }
    }
}
