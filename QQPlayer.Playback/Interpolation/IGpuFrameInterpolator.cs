using Vortice.Direct3D12;

namespace QQPlayer.Playback.Interpolation;

/// <summary>
/// GPU-resident frame interpolation backend running purely on D3D12 / DirectML resources.
/// Implementations must not read back full frames to CPU memory.
/// </summary>
public interface IGpuFrameInterpolator : IDisposable
{
    string Name { get; }
    bool IsReady { get; }

    /// <summary>
    /// Interpolates between <paramref name="frame0"/> and <paramref name="frame1"/> at
    /// normalized phase <paramref name="timestep"/> in (0, 1), writing into <paramref name="outputTexture"/>.
    /// Both source textures and outputTexture are in <see cref="ResourceStates.UnorderedAccess"/> or
    /// <see cref="ResourceStates.NonPixelShaderResource"/> as managed by the caller; see implementation contract.
    /// Returns true when interpolation executed on GPU; false if bypassed/failed.
    /// </summary>
    bool Interpolate(
        ID3D12Device device,
        ID3D12CommandQueue commandQueue,
        ID3D12Resource frame0,
        ID3D12Resource frame1,
        int width,
        int height,
        float timestep,
        ID3D12Resource outputTexture,
        float inferenceScale);

    void Reset();
}
