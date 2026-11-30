namespace Gopaint.Core.Tests;

public class ScaffoldTests
{
    [Fact]
    public void CoreAssembly_HasNoGodotReference()
    {
        var refs = typeof(Gopaint.Core.CoreInfo).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(refs, r => r.Name!.StartsWith("Godot", StringComparison.Ordinal));
    }
}
