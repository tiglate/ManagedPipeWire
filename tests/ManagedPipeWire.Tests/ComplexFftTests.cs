using NUnit.Framework;

namespace ManagedPipeWire.Tests;

[TestFixture]
public sealed class ComplexFftTests
{
    [TestCase(1)]
    [TestCase(28)]
    [TestCase(30)]
    [TestCase(49)]
    [TestCase(67)]
    public void TransformMatchesDirectDft(int size)
    {
        float[] input = new float[2 * size];
        for (int i = 0; i < input.Length; i++) input[i] = (float)Math.Sin(i * 0.31);
        float[] output = new float[input.Length];
        new ComplexFft(size).Transform(input, output);

        var expected = new float[input.Length];
        for (int bin = 0; bin < size; bin++)
        {
            double real = 0, imaginary = 0;
            for (int sample = 0; sample < size; sample++)
            {
                double angle = -2 * Math.PI * bin * sample / size;
                double cosine = Math.Cos(angle), sine = Math.Sin(angle);
                real += input[2 * sample] * cosine - input[2 * sample + 1] * sine;
                imaginary += input[2 * sample] * sine + input[2 * sample + 1] * cosine;
            }
            expected[2 * bin] = (float)real;
            expected[2 * bin + 1] = (float)imaginary;
        }
        Assert.That(output, Is.EqualTo(expected).Within(0.0001));
    }

    [Test]
    public void TransformRejectsBuffersShorterThanItsComplexSize()
    {
        var fft = new ComplexFft(4);
        Assert.That(fft.Size, Is.EqualTo(4));
        Assert.That(() => fft.Transform(new float[7], new float[8]), Throws.ArgumentException);
        Assert.That(() => fft.Transform(new float[8], new float[7]), Throws.ArgumentException);
    }
}
