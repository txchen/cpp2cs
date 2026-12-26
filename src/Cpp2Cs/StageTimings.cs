using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Cpp2Cs;

enum TimingStage { Other, Load, Native, Compile, Parity }

sealed class StageTimings : IDisposable
{
    readonly long[] ticks = new long[Enum.GetValues<TimingStage>().Length];
    long start = Stopwatch.GetTimestamp();
    TimingStage current;

    public void Start(TimingStage stage)
    {
        long now = Stopwatch.GetTimestamp();
        ticks[(int)current] += now - start;
        start = now;
        current = stage;
    }

    public readonly record struct Scope(StageTimings Timings, TimingStage Previous) : IDisposable
    {
        public void Dispose() => Timings.Start(Previous);
    }

    public Scope Measure(TimingStage stage)
    {
        var scope = new Scope(this, current);
        Start(stage);
        return scope;
    }

    public static EmitResult Emit(CSharpCompilation compilation, Stream stream, StageTimings? timings)
    {
        using var scope = timings?.Measure(TimingStage.Compile);
        return compilation.Emit(stream);
    }

    static double Ms(long value) => Math.Round(value * 1000.0 / Stopwatch.Frequency, 3);

    public (double Compile, double Parity) Elapsed()
    {
        Start(current);
        return (Ms(ticks[(int)TimingStage.Compile]), Ms(ticks[(int)TimingStage.Parity]));
    }

    public void Dispose()
    {
        Start(TimingStage.Other);
        Console.Error.WriteLine(JsonSerializer.Serialize(new
        {
            loadMs = Ms(ticks[(int)TimingStage.Load]), nativeMs = Ms(ticks[(int)TimingStage.Native]),
            compileMs = Ms(ticks[(int)TimingStage.Compile]), parityMs = Ms(ticks[(int)TimingStage.Parity]),
            otherMs = Ms(ticks[(int)TimingStage.Other]), totalMs = Ms(ticks.Sum())
        }));
    }
}
