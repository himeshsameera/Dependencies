using System;

namespace Dependencies;

[Flags]
internal enum PeTypes
{
    Executable = 0x02,
    Dll = 0x2000,
}

[Flags]
public enum ModuleFlag
{
    NoFlag = 0x00,

    DelayLoad = 0x01,
    ClrReference = 0x02,
    ApiSet = 0x04,
    ApiSetExt = 0x08,
    NotFound = 0x10,
    MissingImports = 0x20,
    ChildrenError = 0x40,
    SXSManifestError = 0x80,
}
