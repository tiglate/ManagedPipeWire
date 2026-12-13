using NUnit.Framework;

namespace ManagedPipeWire.Tests;

[TestFixture]
public sealed class AudioProcessingTests
{
    [Test]
    public void BalanceRampsToTheRequestedChannelAndBackToCenter()
    {
        var processor = new BalanceProcessor();
        float[] stereo = [1, 1, 1, 1];
        processor.Process(stereo);
        Assert.That(stereo, Is.All.EqualTo(1f));

        processor.Set(-3);
        processor.Process(stereo);
        Assert.That(processor.Balance, Is.EqualTo(-1));
        Assert.That(stereo, Is.EqualTo(new float[] { 1, 0.5f, 1, 0 }));

        processor.Set(double.NaN);
        stereo.AsSpan().Fill(1);
        processor.Process(stereo);
        Assert.That(stereo, Is.EqualTo(new float[] { 1, 0.5f, 1, 1 }));
        Assert.That(BalanceProcessor.Gains(0.5), Is.EqualTo((0.5f, 1f)));
    }

    [Test]
    public void EqualizerNormalizationClampsAndPadsWithoutAliasingInput()
    {
        double[] bands = [-20, double.NaN, 25];
        EqualizerSettings settings = new() { IsEnabled = true, Preamp = 10, Bands = bands };
        EqualizerSettings normalized = settings.Normalized();
        bands[0] = 0;

        Assert.That(normalized.Preamp, Is.EqualTo(8));
        Assert.That(normalized.Bands, Is.EqualTo(new double[] { -12, 0, 12, 0, 0, 0, 0, 0, 0, 0 }));
        Assert.That(normalized.SameAs(normalized.Normalized()), Is.True);
        Assert.That(normalized.SameAs(normalized with { Preamp = 0 }), Is.False);
        Assert.That(normalized.SameAs(EqualizerSettings.Flat), Is.False);
        Assert.That(normalized.SameAs(null), Is.False);
    }

    [Test]
    public void EqualizerAppliesPreampAndClipsBothChannels()
    {
        var processor = new EqualizerProcessor(48000);
        processor.Set(new EqualizerSettings { IsEnabled = true, Preamp = 6 });
        float[] output = [0.25f, -0.25f, 0.9f, -0.9f];
        processor.Process(output);
        Assert.That(output, Is.EqualTo(new float[] { 0.4988f, -0.4988f, 1, -1 }).Within(0.0001));

        processor.Set(EqualizerSettings.Flat);
        processor.Process(output);
        Assert.That(output, Is.EqualTo(new float[] { 0.4988f, -0.4988f, 1, -1 }).Within(0.0001));
    }

    [Test]
    public void EqualizerBoostsItsCenterFrequency()
    {
        var processor = new EqualizerProcessor(48000);
        double[] bands = new double[EqualizerSettings.BandCount];
        bands[5] = 6;
        processor.Set(new EqualizerSettings { IsEnabled = true, Bands = bands });
        float[] samples = new float[4096 * 2];
        for (int i = 0; i < samples.Length / 2; i++)
        {
            samples[2 * i] = 0.2f * (float)Math.Sin(2 * Math.PI * i / 48);
            samples[2 * i + 1] = -samples[2 * i];
        }
        processor.Process(samples);
        Assert.That(samples.AsSpan(2048 * 2).ToArray().Max(), Is.EqualTo(0.399).Within(0.002));
    }

    [Test]
    public void SpectrumFindsAToneOnlyAfterCollectingAFullWindow()
    {
        const int rate = 48000;
        const int bandCount = 16;
        var analyzer = new SpectrumAnalyzer { SampleRate = rate };
        float[] samples = new float[4096 * 2];
        for (int frame = 0; frame < samples.Length / 2; frame++)
        {
            float sample = 0.25f * (float)Math.Sin(2 * Math.PI * 1000 * frame / rate);
            samples[2 * frame] = samples[2 * frame + 1] = sample;
        }
        float[] bands = new float[bandCount];
        analyzer.Write(samples);
        Assert.That(analyzer.Read(bands), Is.False);
        analyzer.Enabled = true;
        analyzer.Write(samples.AsSpan(0, 512 * 2));
        Assert.That(analyzer.Read(bands), Is.False);
        analyzer.Write(samples);
        Assert.That(analyzer.Read(bands), Is.True);
        int peak = Array.IndexOf(bands, bands.Max());
        Assert.That(peak, Is.InRange(7, 9));
        Assert.That(bands[peak], Is.GreaterThan(0.7f));
        Assert.That(analyzer.Read(new float[bandCount]), Is.True);
        Assert.That(analyzer.Read([]), Is.False);
        analyzer.Enabled = false;
        Assert.That(analyzer.Read(bands), Is.False);
        Assert.That(bands, Is.All.Zero);
    }
}
