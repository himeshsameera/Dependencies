using Dependencies.ClrPh;
using NUnit.Framework;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class ApiSetSchemaTests
{
    [Test]
    public void CanLookUpEverySystemContract()
    {
        var schema = Phlib.GetApiSetSchema();
        foreach (var contract in schema.GetAll())
        {
            Assert.That(schema.Lookup(contract.Key), Is.EqualTo(contract.Value), contract.Key);
        }
    }

    [Test]
    public void V6LookupIgnoresCaseAndOnlyTheFinalRevision()
    {
        using var pe = new PE(TestEnvironment.TestDataPath("apisetschema.v6.dll"));
        Assert.That(pe.Load(), Is.True);
        var schema = pe.GetApiSetSchema();

        Assert.That(schema.Lookup("API-MS-WIN-CORE-FILE-L1-1-0"), Is.EqualTo(new[] { "kernelbase.dll" }));
        Assert.That(schema.Lookup("api-ms-win-core-file-l1-10-0"), Is.Null);
    }

    [TestCase("apisetschema.v2.dll")]
    [TestCase("apisetschema.v4.dll")]
    [TestCase("apisetschema.v6.dll")]
    public void SelectsTheImporterOverrideBeforeTheDefaultHost(string fileName)
    {
        using var pe = new PE(TestEnvironment.TestDataPath(fileName));
        Assert.That(pe.Load(), Is.True);
        var target = pe.GetApiSetSchema().Lookup("api-ms-win-core-io-l1-1-0");

        Assert.That(target.GetHost("KERNEL32.DLL"), Is.EqualTo("kernelbase.dll"));
        Assert.That(target.GetHost("other.dll"), Is.EqualTo("kernel32.dll"));
        Assert.That(target.GetHost(null), Is.EqualTo("kernel32.dll"));
    }
}
