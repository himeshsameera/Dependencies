using Dependencies.ClrPh;
using NUnit.Framework;
using System.Buffers.Binary;
using System.IO;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class ApiSetSchemaTests
{
    [Test]
    public void CanLookUpEverySystemContract()
    {
        var schema = Phlib.GetApiSetSchema();
        Assert.That(schema.GetAll(), Is.Not.Empty);
        foreach (var contract in schema.GetAll())
        {
            Assert.That(schema.Lookup(contract.Key), Is.EqualTo(contract.Value), contract.Key);
        }
    }

    [Test]
    public void V6LookupIgnoresCaseAndOnlyTheFinalRevision()
    {
        var schema = PeSnapshot.Read(TestEnvironment.TestDataPath("apisetschema.v6.dll"), PeReadOptions.ApiSetSchema).ApiSetSchema;

        Assert.That(schema.Lookup("API-MS-WIN-CORE-FILE-L1-1-0"), Is.EqualTo(["kernelbase.dll"]));
        Assert.That(schema.Lookup("api-ms-win-core-file-l1-10-0"), Is.Null);
    }

    [TestCase("apisetschema.v2.dll", "ms-win-core-handle-l1-1-0")]
    [TestCase("apisetschema.v4.dll", "ms-win-core-handle-l1-1-0")]
    [TestCase("apisetschema.v6.dll", "api-ms-win-core-handle-l1-1-0")]
    public void EnumeratesContractAndHost(string fileName, string contract)
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath(fileName), PeReadOptions.ApiSetSchema);
        var entry = image.ApiSetSchema.GetAll().Single(pair => pair.Key == contract);
        Assert.That(entry.Value, Is.EqualTo(new[] { "kernelbase.dll" }));
    }

    [TestCase("apisetschema.v2.dll")]
    [TestCase("apisetschema.v4.dll")]
    [TestCase("apisetschema.v6.dll")]
    public void SelectsTheImporterOverrideBeforeTheDefaultHost(string fileName)
    {
        var pe = PeSnapshot.Read(TestEnvironment.TestDataPath(fileName), PeReadOptions.ApiSetSchema);
        var target = pe.ApiSetSchema.Lookup("api-ms-win-core-io-l1-1-0");

        Assert.That(target.GetHost("KERNEL32.DLL"), Is.EqualTo("kernelbase.dll"));
        Assert.That(target.GetHost("other.dll"), Is.EqualTo("kernel32.dll"));
        Assert.That(target.GetHost(null), Is.EqualTo("kernel32.dll"));
    }

    [TestCase(2)]
    [TestCase(4)]
    [TestCase(6)]
    public void RejectsOutOfRangeImporterNames(int version)
    {
        var schema = ReadModifiedSchema(version, (bytes, start) =>
        {
            // Locate the first redirection's NameOffset. V2 and V4 have inline
            // entry arrays and a header before the redirections. V6 uses offsets.
            int Offset(int field) => BitConverter.ToInt32(bytes, start + field);
            var nameField = start + (version switch
            {
                2 => Offset(8 + 8) + 4,
                4 => Offset(16 + 20) + 8 + 4,
                _ => Offset(Offset(16) + 16) + 4
            });
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(nameField), uint.MaxValue - 1);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(nameField + 4), 4);
        });

        Assert.That(schema.GetAll(), Is.Empty);
    }

    [TestCase(4, 16)] // Declared size truncates the namespace header.
    [TestCase(4, -1)] // Declared size exceeds the section.
    [TestCase(12, -1)] // The entry count would exceed the available bytes.
    [TestCase(16, -4)] // The entry table starts outside the section.
    public void RejectsInvalidV6HeaderRanges(int field, int value)
    {
        var schema = ReadModifiedSchema(6, (bytes, start) =>
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(start + field), value));

        Assert.That(schema.GetAll(), Is.Empty);
    }

    private static ApiSetSchema ReadModifiedSchema(int version, Action<byte[], int> modify)
    {
        var bytes = File.ReadAllBytes(TestEnvironment.TestDataPath($"apisetschema.v{version}.dll"));
        using var pe = new PEReader(new MemoryStream(bytes));
        var section = pe.PEHeaders.SectionHeaders.Single(header => header.Name == ".apiset");
        modify(bytes, section.PointerToRawData);

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            return PeSnapshot.Read(path, PeReadOptions.ApiSetSchema).ApiSetSchema;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
