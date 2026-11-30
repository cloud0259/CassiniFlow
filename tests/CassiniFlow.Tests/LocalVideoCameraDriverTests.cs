using CassiniFlow.Domain.Models;
using CassiniFlow.Infrastructure.Adapters;
using CassiniFlow.Infrastructure.Codecs;
using CassiniFlow.Infrastructure.Factories;
using CassiniFlow.Infrastructure.Synthetic;
using Xunit;

namespace CassiniFlow.Tests;

public class LocalVideoCameraDriverTests
{
    private static string CreateTempSerFile(int width = 128, int height = 96, int frames = 6, bool isBayer = false)
    {
        string path = Path.Combine(Path.GetTempPath(), $"CassiniFlow_LocalVidTest_{Guid.NewGuid():N}.ser");
        var seq = SyntheticAstroGenerator.GenerateSequence(
            isBayer ? SyntheticSubject.LunarClaviusMono : SyntheticSubject.SaturnRingsRgb,
            frameCount: frames,
            width: width,
            height: height);

        int channels = isBayer ? 1 : seq[0].Channels;
        using var writer = new SerStreamWriter(
            outputPath: path,
            width: width,
            height: height,
            channels: channels,
            pixelDepthPerPlane: 16,
            isBayerRaw: isBayer,
            bayerPattern: BayerPattern.Rggb);
        foreach (var f in seq)
        {
            writer.WriteFrame(f);
        }
        writer.Finish();
        return path;
    }

    [Fact]
    public async Task LocalVideoCameraDriver_StreamsSerLoopsAndSupportsPauseSeekAndBayerOverride()
    {
        string serPath = CreateTempSerFile(width: 128, height: 96, frames: 5, isBayer: true);
        try
        {
            using var driver = new LocalVideoCameraDriver(new MediaReaderFactory());
            var cameras = driver.DiscoverCameras();
            Assert.Single(cameras);
            Assert.True(cameras[0].IsLocalVideo);

            Assert.True(driver.Connect(LocalVideoCameraDriver.LocalVideoCameraId));
            Assert.True(driver.LoadVideoFile(serPath, out string? err), err);

            driver.SetLoop(loop: true, resetStackOnLoop: true);
            driver.SetPlaybackSpeed(LocalVideoPlaybackMode.MaxSpeed, 60);
            driver.SetBayerOverride(LocalVideoBayerOverride.Bggr);

            int loopedCount = 0;
            var received = new List<AstroFrame>();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            driver.VideoLooped += () => Interlocked.Increment(ref loopedCount);

            driver.StartVideoStream(new CameraStreamConfig(), f =>
            {
                lock (received)
                {
                    received.Add(f);
                    if (received.Count >= 8)
                    {
                        tcs.TrySetResult();
                    }
                }
            });

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(4000));
            Assert.Same(tcs.Task, completed);

            driver.SetPaused(true);
            var pausedState = driver.GetPlaybackState();
            Assert.True(pausedState.IsPaused);
            Assert.True(pausedState.IsLoaded);
            Assert.Equal(5, pausedState.TotalFrames);

            driver.SeekFrame(2);
            Assert.Equal(2, driver.GetPlaybackState().CurrentFrameIndex);

            driver.StopVideoStream();
            driver.Disconnect();

            Assert.True(Volatile.Read(ref loopedCount) >= 1);
            lock (received)
            {
                Assert.True(received.Count >= 8);
                Assert.All(received, f =>
                {
                    Assert.Equal(128, f.Width);
                    Assert.Equal(96, f.Height);
                    Assert.True(f.IsBayerRaw);
                    Assert.Equal(BayerPattern.Bggr, f.BayerPattern);
                });
            }
        }
        finally
        {
            if (File.Exists(serPath)) File.Delete(serPath);
        }
    }

    [Fact]
    public void CompositeCameraDriver_RoutesLocalVideoAndSyntheticCleanly()
    {
        using var composite = CompositeCameraDriver.CreateDefault(new MediaReaderFactory());
        var cams = composite.DiscoverCameras();
        Assert.Contains(cams, c => c.Id == LocalVideoCameraDriver.LocalVideoCameraId);
        Assert.Contains(cams, c => c.Id == SyntheticCameraDriver.SimSaturnCameraId);

        Assert.True(composite.Connect(LocalVideoCameraDriver.LocalVideoCameraId));
        Assert.True(composite.IsConnected);
        Assert.True(composite.ConnectedCamera?.IsLocalVideo);

        composite.Disconnect();
        Assert.False(composite.IsConnected);
    }

    [Fact]
    public void LocalVideoCameraDriver_AutoDetectsBayerFromSharpCapSidecarOn3ChMonoFrame()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"CassiniFlow_SidecarTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeAvi = Path.Combine(tempDir, "Jupiter_Test.avi");
            string sidecar = Path.Combine(tempDir, "Jupiter_Test.CameraSettings.txt");
            File.WriteAllText(sidecar, "[ZWO ASI224MC]\nColour Space=RAW8\nBayer=GRBG\n");

            Assert.True(CassiniFlow.Infrastructure.Metadata.AstroMetadataExtractor.TryDetectSidecarBayerPattern(fakeAvi, out var detected));
            Assert.Equal(BayerPattern.Grbg, detected);

            // Simuler une trame 3 canaux R==G==B issue d'OpenCV VideoCapture(ConvertRgb=1)
            var monoRgb = new AstroFrame(16, 16, 3, 8);
            for (int i = 0; i < 16 * 16; i++)
            {
                ushort v = (ushort)((i * 257) % 65535);
                monoRgb.Data[i * 3] = v;
                monoRgb.Data[i * 3 + 1] = v;
                monoRgb.Data[i * 3 + 2] = v;
            }

            var mediaInfo = new CassiniFlow.Domain.Ports.Outbound.MediaInfo(fakeAvi, "AVI", 10, 16, 16, 8, 30, true, detected);
            var processed = LocalVideoCameraDriver.ApplyBayerDetectionAndOverride(monoRgb, LocalVideoBayerOverride.Auto, mediaInfo);

            Assert.Equal(1, processed.Channels);
            Assert.True(processed.IsBayerRaw);
            Assert.Equal(BayerPattern.Grbg, processed.BayerPattern);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
