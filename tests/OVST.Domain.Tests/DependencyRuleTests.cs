using Xunit;

namespace OVST.Domain.Tests;

/// <summary>Guards the agreed layering: Domain must not reference UI, storage, PDF, ONNX or image libraries.</summary>
public class DependencyRuleTests
{
    [Fact]
    public void Domain_HasNoForbiddenReferences()
    {
        string[] forbidden = ["Avalonia", "Velopack", "Sqlite", "PdfSharp", "MigraDoc", "OnnxRuntime", "SkiaSharp"];
        var refs = typeof(OVST.Domain.InspectionLifecycle).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? "").ToList();
        foreach (var f in forbidden)
            Assert.DoesNotContain(refs, r => r.Contains(f, StringComparison.OrdinalIgnoreCase));
    }
}
