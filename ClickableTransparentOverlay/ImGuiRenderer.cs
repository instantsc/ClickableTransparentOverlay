using ImDrawIdx = System.UInt16;
using Vortice.DXGI;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.D3DCompiler;
using Vortice.Mathematics;
using System.Numerics;
using System.Collections.Generic;
using System.Diagnostics;
using System;
using System.Linq;
using Hexa.NET.ImGui;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.PixelFormats;

namespace ClickableTransparentOverlay;

internal sealed unsafe class ImGuiRenderer : IDisposable
{
    private const int VertexConstantBufferSize = 16 * 4;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _deviceContext;
    private ID3D11Buffer _vertexBuffer;
    private ID3D11Buffer _indexBuffer;
    private Blob _vertexShaderBlob;
    private ID3D11VertexShader _vertexShader;
    private ID3D11InputLayout _inputLayout;
    private ID3D11Buffer _constantBuffer;
    private Blob _pixelShaderBlob;
    private ID3D11PixelShader _pixelShader;
    private ID3D11SamplerState _fontSampler;
    private ID3D11RasterizerState _rasterizerState;
    private ID3D11BlendState _blendState;
    private ID3D11DepthStencilState _depthStencilState;
    private int _vertexBufferSize = 5000, _indexBufferSize = 10000;
    private readonly Dictionary<IntPtr, (ID3D11Texture2D Texture, ID3D11ShaderResourceView View)> _textureResources = new();

    public ImGuiRenderer(ID3D11Device device, ID3D11DeviceContext deviceContext, int width, int height)
    {
        _device = device;
        _deviceContext = deviceContext;

        device.AddRef();
        deviceContext.AddRef();

        ImGui.CreateContext();
        var io = ImGui.GetIO();
        io.BackendFlags |= ImGuiBackendFlags.RendererHasVtxOffset; // We can honor the ImDrawCmd::VtxOffset field, allowing for large meshes.
        io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures; // We can honor ImGuiPlatformIO::Textures[] requests during render.
        var platformIo = ImGui.GetPlatformIO();
        platformIo.RendererTextureMaxWidth = 16384;  // D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION
        platformIo.RendererTextureMaxHeight = 16384; // D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard;
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        io.ConfigErrorRecoveryEnableAssert = false;
        ImGui.StyleColorsDark();
        Resize(width, height);
        CreateDeviceObjects();
    }

    public void Update(float deltaTime, Action doRender)
    {
        var io = ImGui.GetIO();
        io.DeltaTime = deltaTime;
        ImGui.NewFrame();
        doRender?.Invoke();
        ImGui.Render();
    }

    public void Render()
    {
        var data = ImGui.GetDrawData();
        // Avoid rendering when minimized
        if (data.DisplaySize.X <= 0.0f || data.DisplaySize.Y <= 0.0f)
            return;

        // Catch up with texture updates. Most of the times, the list will have 1 element with an OK status, aka nothing to do.
        // (This almost always points to ImGui::GetPlatformIO().Textures[] but is part of ImDrawData to allow overriding or disabling texture updates).
        var textures = data.Textures;
        for (var i = 0; i < textures.Size; i++)
        {
            var tex = textures[i];
            if (tex.Status != ImTextureStatus.Ok)
                UpdateTexture(tex);
        }

        var ctx = _deviceContext;

        if (_vertexBuffer == null || _vertexBufferSize < data.TotalVtxCount)
        {
            _vertexBuffer?.Release();

            _vertexBufferSize = data.TotalVtxCount + 5000;
            var desc = new BufferDescription(
                (uint)(_vertexBufferSize * sizeof(ImDrawVert)),
                BindFlags.VertexBuffer,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write);
            _vertexBuffer = _device.CreateBuffer(desc);
        }

        if (_indexBuffer == null || _indexBufferSize < data.TotalIdxCount)
        {
            _indexBuffer?.Release();

            _indexBufferSize = data.TotalIdxCount + 10000;

            var desc = new BufferDescription(
                (uint)(_indexBufferSize * sizeof(ImDrawIdx)),
                BindFlags.IndexBuffer,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write);

            _indexBuffer = _device.CreateBuffer(desc);
        }

        // Upload vertex/index data into a single contiguous GPU buffer
        var vertexResource = ctx.Map(_vertexBuffer, 0, MapMode.WriteDiscard);
        var indexResource = ctx.Map(_indexBuffer, 0, MapMode.WriteDiscard);
        var vertexResourcePointer = (ImDrawVert*)vertexResource.DataPointer;
        var indexResourcePointer = (ImDrawIdx*)indexResource.DataPointer;
        for (var n = 0; n < data.CmdLists.Size; n++)
        {
            var cmdlList = data.CmdLists[n];

            var vertBytes = cmdlList.VtxBuffer.Size * sizeof(ImDrawVert);
            Buffer.MemoryCopy((void*)cmdlList.VtxBuffer.Data, vertexResourcePointer, vertBytes, vertBytes);

            var idxBytes = cmdlList.IdxBuffer.Size * sizeof(ImDrawIdx);
            Buffer.MemoryCopy((void*)cmdlList.IdxBuffer.Data, indexResourcePointer, idxBytes, idxBytes);

            vertexResourcePointer += cmdlList.VtxBuffer.Size;
            indexResourcePointer += cmdlList.IdxBuffer.Size;
        }

        ctx.Unmap(_vertexBuffer, 0);
        ctx.Unmap(_indexBuffer, 0);

        // Setup orthographic projection matrix into our constant buffer
        // Our visible imgui space lies from draw_data.DisplayPos (top left) to draw_data.DisplayPos+data_data.DisplaySize (bottom right). DisplayPos is (0,0) for single viewport apps.

        var constResource = ctx.Map(_constantBuffer, 0, MapMode.WriteDiscard);
        var span = constResource.AsSpan<float>(VertexConstantBufferSize);
        var left = data.DisplayPos.X;
        var right = data.DisplayPos.X + data.DisplaySize.X;
        var top = data.DisplayPos.Y;
        var bottom = data.DisplayPos.Y + data.DisplaySize.Y;
        float[] mvp =
        {
            2.0f / (right - left), 0.0f, 0.0f, 0.0f,
            0.0f, 2.0f / (top - bottom), 0.0f, 0.0f,
            0.0f, 0.0f, 0.5f, 0.0f,
            (right + left) / (left - right), (top + bottom) / (bottom - top), 0.5f, 1.0f,
        };
        mvp.CopyTo(span);
        ctx.Unmap(_constantBuffer, 0);
        //BackupDX11State(ctx); // only required if imgui is injected + drawn on existing process.
        SetupRenderState(data, ctx);
        // Render command lists
        // (Because we merged all buffers into a single one, we maintain our own offset into them)
        var globalIdxOffset = 0;
        var globalVtxOffset = 0;
        for (var n = 0; n < data.CmdLists.Size; n++)
        {
            var cmdList = data.CmdLists[n];
            for (var i = 0; i < cmdList.CmdBuffer.Size; i++)
            {
                var cmd = cmdList.CmdBuffer[i];
                if (cmd.UserCallback != (void*)IntPtr.Zero)
                {
                    throw new NotImplementedException("user callbacks not implemented");
                }

                ctx.RSSetScissorRect(
                    (int)cmd.ClipRect.X,
                    (int)cmd.ClipRect.Y,
                    (int)(cmd.ClipRect.Z - cmd.ClipRect.X),
                    (int)(cmd.ClipRect.W - cmd.ClipRect.Y));

                if (_textureResources.TryGetValue((IntPtr)cmd.GetTexID(), out var texture))
                {
                    ctx.PSSetShaderResource(0, texture.View);
                }

                ctx.DrawIndexed(cmd.ElemCount, (uint)(cmd.IdxOffset + globalIdxOffset), (int)(cmd.VtxOffset + globalVtxOffset));
            }

            globalIdxOffset += cmdList.IdxBuffer.Size;
            globalVtxOffset += cmdList.VtxBuffer.Size;
        }

        //RestoreDX11State(ctx); // only required if imgui is injected + drawn on existing process.
    }

    public void Dispose()
    {
        if (_device == null)
            return;

        DeRegisterAllTexture();
        _fontSampler?.Release();
        _indexBuffer?.Release();
        _vertexBuffer?.Release();
        _blendState?.Release();
        _depthStencilState?.Release();
        _rasterizerState?.Release();
        _pixelShader?.Release();
        _pixelShaderBlob?.Release();
        _constantBuffer?.Release();
        _inputLayout?.Release();
        _vertexShader?.Release();
        _vertexShaderBlob?.Release();
    }

    public void Resize(int width, int height)
    {
        ImGui.GetIO().DisplaySize = new Vector2(width, height);
    }

    public IntPtr CreateImageTexture(Image<Rgba32> image, Format format)
    {
        var texDesc = new Texture2DDescription(format, (uint)image.Width, (uint)image.Height, 1, 1);
        Image<Rgba32>? imageCopy = null;
        try
        {
            if (!image.DangerousTryGetSinglePixelMemory(out var memory))
            {
                var configuration = image.GetConfiguration().Clone();
                configuration.PreferContiguousImageBuffers = true;
                imageCopy = image.Clone(configuration);
                if (!imageCopy.DangerousTryGetSinglePixelMemory(out memory))
                {
                    throw new Exception("Unable to get a contiguous memory for the provided image or clone it. " +
                                        "Make sure you set PreferContiguousImageBuffers for the image configuration");
                }
            }

            using var imageMemoryHandle = memory.Pin();
            var subResource = new SubresourceData(imageMemoryHandle.Pointer, texDesc.Width * 4);
            var texture = _device.CreateTexture2D(texDesc, new[] { subResource });
            var resViewDesc = new ShaderResourceViewDescription(texture, ShaderResourceViewDimension.Texture2D, format, 0, texDesc.MipLevels);
            return RegisterTexture(texture, _device.CreateShaderResourceView(texture, resViewDesc));
        }
        finally
        {
            imageCopy?.Dispose();
        }
    }

    public bool RemoveImageTexture(IntPtr handle)
    {
        if (!UnregisterTexture(handle, out var pair))
            return false;
        pair.View.Dispose();
        pair.Texture.Dispose();
        return true;
    }

    // Port of ImGui_ImplDX11_UpdateTexture (imgui commit 372fd27): handles ImGuiBackendFlags_RendererHasTextures.
    private void UpdateTexture(ImTextureDataPtr tex)
    {
        if (tex.Status == ImTextureStatus.WantCreate)
        {
            if (tex.Format != ImTextureFormat.Rgba32)
            {
                throw new Exception($"Unsupported texture format {tex.Format}");
            }

            var texDesc = new Texture2DDescription(Format.R8G8B8A8_UNorm, (uint)tex.Width, (uint)tex.Height, 1, 1);
            var subResource = new SubresourceData(tex.GetPixels(), (uint)tex.GetPitch());
            var texture = _device.CreateTexture2D(texDesc, new[] { subResource });

            var srvDesc = new ShaderResourceViewDescription(
                texture, ShaderResourceViewDimension.Texture2D, Format.R8G8B8A8_UNorm, 0, texDesc.MipLevels);
            var view = _device.CreateShaderResourceView(texture, srvDesc);

            // Store identifiers. The (texture, view) pair is kept in _textureResources — this dictionary is the
            // managed owner; without it, Vortice's GC finalizers would release the native COM objects under imgui.
            RegisterTexture(texture, view);
            tex.SetTexID(view.NativePointer);
            tex.SetStatus(ImTextureStatus.Ok);
        }
        else if (tex.Status == ImTextureStatus.WantUpdates)
        {
            // Update selected blocks. We only ever write to texture regions which have never been used before!
            var (texture, _) = _textureResources[tex.TexID];
            var updates = tex.Updates;
            for (var i = 0; i < updates.Size; i++)
            {
                var r = updates[i];
                var box = new Box(r.X, r.Y, 0, r.X + r.W, r.Y + r.H, 1);
                _deviceContext.UpdateSubresource(texture, 0, box, (IntPtr)tex.GetPixelsAt(r.X, r.Y), (uint)tex.GetPitch(), 0);
            }
            tex.SetStatus(ImTextureStatus.Ok);
        }

        if (tex.Status == ImTextureStatus.WantDestroy && tex.UnusedFrames > 0)
            DestroyTexture(tex);
    }

    private void DestroyTexture(ImTextureDataPtr tex)
    {
        if (UnregisterTexture(tex.TexID, out var pair))
        {
            pair.View.Dispose();
            pair.Texture.Dispose();
        }

        // Clear identifiers and mark as destroyed (imgui frees the ImTextureData once it sees Destroyed status).
        tex.SetTexID(ImTextureID.Null);
        tex.SetStatus(ImTextureStatus.Destroyed);
        tex.BackendUserData = null;
    }

    public void UpdateFontTexture(Overlay.FontLoadDelegate fontLoadFunc)
    {
        // With RendererHasTextures, imgui recreates the atlas texture itself (WantCreate) and queues the
        // old one for destruction (WantDestroy), which Render() -> UpdateTexture() services. We only rebuild
        // the font list here.
        var io = ImGui.GetIO();
        io.Fonts.Clear();
        var config = ImGui.ImFontConfig();
        fontLoadFunc(config);
        config.Destroy();
    }

    public Overlay.FontLoadDelegate MakeFontLoadDelegate(string fontPathName, float fontSize)
    {
        return config =>
        {
            var io = ImGui.GetIO();

            if (fontPathName == "Default")
            {
                io.Fonts.AddFontDefaultVector(config);
            }
            else
            {
                io.Fonts.AddFontFromFileTTF(fontPathName, fontSize, config);
            }
        };
    }

    private void SetupRenderState(ImDrawDataPtr drawData, ID3D11DeviceContext ctx)
    {
        var viewport = new Viewport(0f, 0f, drawData.DisplaySize.X, drawData.DisplaySize.Y, 0f, 1f);
        ctx.RSSetViewport(viewport);
        var stride = sizeof(ImDrawVert);
        ctx.IASetInputLayout(_inputLayout);
        ctx.IASetVertexBuffer(0, _vertexBuffer, (uint)stride);
        ctx.IASetIndexBuffer(_indexBuffer, sizeof(ImDrawIdx) == 2 ? Format.R16_UInt : Format.R32_UInt, 0);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_vertexShader);
        ctx.VSSetConstantBuffer(0, _constantBuffer);
        ctx.PSSetShader(_pixelShader);
        ctx.PSSetSampler(0, _fontSampler);
        ctx.GSSetShader(null);
        ctx.HSSetShader(null);
        ctx.DSSetShader(null);
        ctx.CSSetShader(null);

        ctx.OMSetBlendState(_blendState, new Color4(0f, 0f, 0f, 0f));
        ctx.OMSetDepthStencilState(_depthStencilState);
        ctx.RSSetState(_rasterizerState);
    }

    void CreateFontSampler()
    {
        var samplerDesc = new SamplerDescription(
            Filter.MinMagMipLinear,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            0f,
            0,
            ComparisonFunction.Always,
            0f,
            0f);

        _fontSampler = _device.CreateSamplerState(samplerDesc);
    }

    private IntPtr RegisterTexture(ID3D11Texture2D texture, ID3D11ShaderResourceView view)
    {
        var imguiId = view.NativePointer;
        _textureResources.TryAdd(imguiId, (texture, view));
        return imguiId;
    }

    private bool UnregisterTexture(IntPtr texturePtr, out (ID3D11Texture2D Texture, ID3D11ShaderResourceView View) pair)
    {
        return _textureResources.Remove(texturePtr, out pair);
    }

    private void DeRegisterAllTexture()
    {
        foreach (var key in _textureResources.Keys.ToArray())
        {
            if (UnregisterTexture(key, out var pair))
            {
                pair.View.Dispose();
                pair.Texture.Dispose();
            }
        }
    }

    private void CreateDeviceObjects()
    {
        var vertexShaderCode =
            @"
                    cbuffer vertexBuffer : register(b0)
                    {
                        float4x4 ProjectionMatrix;
                    };

                    struct VS_INPUT
                    {
                        float2 pos : POSITION;
                        float4 col : COLOR0;
                        float2 uv  : TEXCOORD0;
                    };

                    struct PS_INPUT
                    {
                        float4 pos : SV_POSITION;
                        float4 col : COLOR0;
                        float2 uv  : TEXCOORD0;
                    };

                    PS_INPUT main(VS_INPUT input)
                    {
                        PS_INPUT output;
                        output.pos = mul(ProjectionMatrix, float4(input.pos.xy, 0.f, 1.f));
                        output.col = input.col;
                        output.uv  = input.uv;
                        return output;
                    }";
        Compiler.Compile(vertexShaderCode, "main", "vs", "vs_4_0", out _vertexShaderBlob, out _);
        if (_vertexShaderBlob == null)
            throw new Exception("error compiling vertex shader");

        _vertexShader = _device.CreateVertexShader(_vertexShaderBlob);

        var inputElements = new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0, InputClassification.PerVertexData, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0, InputClassification.PerVertexData, 0),
            new InputElementDescription("COLOR", 0, Format.R8G8B8A8_UNorm, 16, 0, InputClassification.PerVertexData, 0),
        };

        _inputLayout = _device.CreateInputLayout(inputElements, _vertexShaderBlob);

        var constBufferDesc = new BufferDescription(
            VertexConstantBufferSize,
            BindFlags.ConstantBuffer,
            ResourceUsage.Dynamic,
            CpuAccessFlags.Write);

        _constantBuffer = _device.CreateBuffer(constBufferDesc);

        var pixelShaderCode =
            @"struct PS_INPUT
                    {
                        float4 pos : SV_POSITION;
                        float4 col : COLOR0;
                        float2 uv  : TEXCOORD0;
                    };

                    sampler sampler0;
                    Texture2D texture0;

                    float4 main(PS_INPUT input) : SV_Target
                    {
                        return input.col * texture0.Sample(sampler0, input.uv);
                    }";
        Compiler.Compile(pixelShaderCode, "main", "ps", "ps_4_0", out _pixelShaderBlob, out _);
        if (_pixelShaderBlob == null)
            throw new Exception("error compiling pixel shader");

        _pixelShader = _device.CreatePixelShader(_pixelShaderBlob);

        var blendDesc = new BlendDescription(Blend.SourceAlpha, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha);
        _blendState = _device.CreateBlendState(blendDesc);

        var rasterDesc = new RasterizerDescription(CullMode.None, FillMode.Solid)
        {
            MultisampleEnable = false,
            ScissorEnable = true
        };
        _rasterizerState = _device.CreateRasterizerState(rasterDesc);

        var depthDesc = new DepthStencilDescription(false, DepthWriteMask.All, ComparisonFunction.Always);
        _depthStencilState = _device.CreateDepthStencilState(depthDesc);

        CreateFontSampler();
    }

#if false
        void BackupDX11State(ID3D11DeviceContext ctx)
        {
            old.ScissorRectsCount = ctx.RSGetScissorRects();
            if (old.ScissorRectsCount > 0)
            {
                ctx.RSGetScissorRects(ref old.ScissorRectsCount, old.ScissorRects);
            }

            old.ViewportsCount = ctx.RSGetViewports();
            if (old.ViewportsCount > 0)
            {
                ctx.RSGetScissorRects(ref old.ViewportsCount, old.ScissorRects);
            }

            old.RS = ctx.RSGetState();
            old.BlendState = ctx.OMGetBlendState(out old.BlendFactor, out old.SampleMask);
            ctx.OMGetDepthStencilState(out old.DepthStencilState, out old.StencilRef);
            ctx.PSGetShaderResources(0, old.PSShaderResource);
            ctx.PSGetSamplers(0, old.PSSampler);
            ctx.PSGetShader(out old.PS, old.PSInstances, ref old.PSInstancesCount);
            ctx.VSGetShader(out old.VS, old.VSInstances, ref old.VSInstancesCount);
            ctx.VSGetConstantBuffers(0, old.VSConstantBuffer);
            ctx.GSGetShader(out old.GS, old.GSInstances, ref old.GSInstancesCount);
            old.PrimitiveTopology = ctx.IAGetPrimitiveTopology();
            ctx.IAGetIndexBuffer(out old.IndexBuffer, out old.IndexBufferFormat, out old.IndexBufferOffset);
            ctx.IAGetVertexBuffers(0, 1, old.VertexBuffer, old.VertexBufferStride, old.VertexBufferOffset);
            old.InputLayout = ctx.IAGetInputLayout();
        }

        void RestoreDX11State(ID3D11DeviceContext ctx)
        {
            ctx.RSSetScissorRects(old.ScissorRects);
            ctx.RSSetViewports(old.Viewports);
            ctx.RSSetState(old.RS);
            old.RS?.Release();
            ctx.OMSetBlendState(old.BlendState, old.BlendFactor, old.SampleMask);
            old.BlendState?.Release();
            ctx.OMSetDepthStencilState(old.DepthStencilState, old.StencilRef);
            old.DepthStencilState?.Release();
            ctx.PSSetShaderResources(0, old.PSShaderResource);
            old.PSShaderResource[0]?.Release();
            ctx.PSSetSamplers(0, old.PSSampler);
            old.PSSampler[0]?.Release();
            ctx.PSSetShader(old.PS, old.PSInstances, old.PSInstancesCount);
            old.PS?.Release();
            for (int i = 0; i < old.PSInstancesCount; i++) old.PSInstances[i]?.Release();
            ctx.VSSetShader(old.VS, old.VSInstances, old.VSInstancesCount);
            old.VS?.Release();
            ctx.VSSetConstantBuffers(0, old.VSConstantBuffer);
            old.VSConstantBuffer[0]?.Release();
            ctx.GSSetShader(old.GS, old.GSInstances, old.GSInstancesCount);
            for (int i = 0; i < old.VSInstancesCount; i++) old.VSInstances[i]?.Release();
            ctx.IASetPrimitiveTopology(old.PrimitiveTopology);
            ctx.IASetIndexBuffer(old.IndexBuffer, old.IndexBufferFormat, old.IndexBufferOffset);
            old.IndexBuffer?.Release();
            ctx.IASetVertexBuffers(0, 1, old.VertexBuffer, old.VertexBufferStride, old.VertexBufferOffset);
            old.VertexBuffer[0]?.Release();
            ctx.IASetInputLayout(old.InputLayout);
            old.InputLayout?.Release();
        }

        class BACKUP_DX11_STATE
        {
            public int ScissorRectsCount = 0, ViewportsCount = 0;
            public RawRect[] ScissorRects = new RawRect[16];
            public Viewport[] Viewports = new Viewport[16];
            public ID3D11RasterizerState RS = default;
            public ID3D11BlendState BlendState = default;
            public Color4 BlendFactor = default;
            public int SampleMask = 0;
            public int StencilRef = 0;
            public ID3D11DepthStencilState DepthStencilState = default;
            public ID3D11ShaderResourceView[] PSShaderResource = new ID3D11ShaderResourceView[1];
            public ID3D11SamplerState[] PSSampler = new ID3D11SamplerState[1];
            public ID3D11PixelShader PS = default;
            public ID3D11VertexShader VS = default;
            public ID3D11GeometryShader GS = default;
            public int PSInstancesCount = 256, VSInstancesCount = 256, GSInstancesCount = 256;
            public ID3D11ClassInstance[] PSInstances = new ID3D11ClassInstance[256];
            public ID3D11ClassInstance[] VSInstances = new ID3D11ClassInstance[256];
            public ID3D11ClassInstance[] GSInstances = new ID3D11ClassInstance[256];
            public PrimitiveTopology PrimitiveTopology = 0;
            public ID3D11Buffer IndexBuffer = default;
            public ID3D11Buffer[] VertexBuffer = new ID3D11Buffer[1], VSConstantBuffer = new ID3D11Buffer[1];
            public int IndexBufferOffset = 0;
            public int[] VertexBufferStride = new int[1], VertexBufferOffset = new int[1];
            public Format IndexBufferFormat = 0;
            public ID3D11InputLayout InputLayout = default;
        } readonly BACKUP_DX11_STATE old = new();
#endif
}
