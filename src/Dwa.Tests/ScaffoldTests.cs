using System.Reflection;

namespace Dwa.Tests;

public class ScaffoldTests
{
    [Fact]
    public void ProtocolAssembly_IsAotCompatible()
    {
        var meta = typeof(Dwa.Protocol.Marker).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        Assert.Contains(meta, a => a.Key == "IsAotCompatible" && a.Value == "True");
    }
}
