using SpeechLib.Qwen3;
using Xunit;

namespace SpeechLib.Tests;

public sealed class Unit_Qwen3ExecutionProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "voicetype-qwen-providers-" + Guid.NewGuid().ToString("N"));

    public Unit_Qwen3ExecutionProviderTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Resolve_Cpu_ShouldKeepEveryGraphOnCpu()
    {
        var plan = Qwen3ExecutionProviders.Resolve("cpu");

        Assert.Equal("cpu", plan.Encoder);
        Assert.Equal("cpu", plan.Decoder);
    }

    [Theory]
    [InlineData("webgpu")]
    [InlineData("webgpu:hp")]
    public void Resolve_WebGpu_ShouldMoveOnlyTheEncoderToWebGpu(string requested)
    {
        var plan = Qwen3ExecutionProviders.Resolve(requested);

        Assert.Equal(requested, plan.Encoder);
        Assert.Equal("cpu", plan.Decoder);
    }

    [Fact]
    public void EmbeddingTable_ShouldReadMappedFloat16RowsWithoutLoadingTheWholeFile()
    {
        var path = Path.Combine(_root, "embed_tokens.bin");
        var rows = new[] { (Half)1.5f, (Half)(-2f), (Half)3.25f, (Half)4f };
        using (var stream = File.Create(path))
            stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(rows.AsSpan()));

        using var table = Qwen3EmbeddingTable.Open(path, rows: 2, columns: 2);
        var row = new float[2];

        table.CopyRow(1, row);

        Assert.Equal(new[] { 3.25f, 4f }, row);
    }

    [Fact]
    public void EmbeddingTable_ShouldReadMappedFloat32Rows()
    {
        var path = Path.Combine(_root, "embed_tokens_fp32.bin");
        var rows = new[] { 1.5f, -2f, 3.25f, 4f };
        using (var stream = File.Create(path))
            stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(rows.AsSpan()));

        using var table = Qwen3EmbeddingTable.Open(path, rows: 2, columns: 2);
        var row = new float[2];

        table.CopyRow(1, row);

        Assert.Equal(new[] { 3.25f, 4f }, row);
    }
}
