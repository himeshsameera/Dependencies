#include "NativeFile.h"
#include <vcclr.h>
#include <bcrypt.h>

using namespace Dependencies;
using namespace ClrPh;
using namespace System::Text;

bool NativeFile::Exists(_In_ String^ Path)
{
    return NativeFile::Exists(Path, false);
}

bool NativeFile::Exists(_In_ String^ Path, bool IsFolder)
{
    pin_ptr<const wchar_t> RawPath = PtrToStringChars(Path);
    Wow64FsRedirectionGuard guard;
    DWORD FileAttributes = GetFileAttributes(RawPath);
    return FileAttributes != INVALID_FILE_ATTRIBUTES && (IsFolder || !(FileAttributes & FILE_ATTRIBUTE_DIRECTORY));
}

System::IO::FileStream^ NativeFile::OpenRead(_In_ String^ Path)
{
    Wow64FsRedirectionGuard guard;
    return System::IO::File::OpenRead(Path);
}

Int64 NativeFile::GetChangeTime(System::IO::FileStream^ stream)
{
    FILE_BASIC_INFO info = {};
    HANDLE handle = stream->SafeFileHandle->DangerousGetHandle().ToPointer();
    BOOL success = GetFileInformationByHandleEx(handle, FileBasicInfo, &info, sizeof(info));
    GC::KeepAlive(stream);
    return success ? info.ChangeTime.QuadPart : 0;
}

void NativeFile::Copy(_In_ String^ sourceFileName, _In_ String^ destFileName)
{
    pin_ptr<const wchar_t> RawSourceFilepath = PtrToStringChars(sourceFileName);
    pin_ptr<const wchar_t> RawDestFilepath = PtrToStringChars(destFileName);

    Wow64FsRedirectionGuard guard;
    CopyFile(RawSourceFilepath, RawDestFilepath, false);
}

String^ NativeFile::GetPartialHashFile(_In_ String^ Path, _In_ size_t FileSize)
{
    bool success = false;
    void* hash = NULL;
    size_t hash_size = 0;

    HANDLE fileHandle = INVALID_HANDLE_VALUE;
    PVOID fileBuffer = NULL;
    ULONG FileSizeRead = 0;

    String^ PartialHash;
    pin_ptr<const wchar_t> RawPath = PtrToStringChars(Path);

    {
        Wow64FsRedirectionGuard guard;
        fileHandle = CreateFile(
            RawPath,
            FILE_GENERIC_READ,
            FILE_SHARE_READ,
            NULL,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            NULL
        );
    }

    if ((INVALID_HANDLE_VALUE == fileHandle))
        goto CleanupExit;

    if (!(fileBuffer = malloc(FileSize)))
        goto CleanupExit;

    if (!ReadFile(
            fileHandle,
            fileBuffer,
            (DWORD) FileSize,
            &FileSizeRead,
            NULL
    ))
        goto CleanupExit;

    if (FileSizeRead != FileSize)
        goto CleanupExit;

    // hash it
    if (!HashBuffer((uint8_t *)fileBuffer, FileSize, BCRYPT_SHA256_ALGORITHM, &hash, &hash_size))
        goto CleanupExit;

    // Convert to hex string
    PartialHash = GetHexString((uint8_t *)hash, hash_size);
    success = TRUE;

CleanupExit:

    if (fileBuffer)
        free(fileBuffer);

    if (fileHandle)
        CloseHandle(fileHandle);

    if (hash)
        free(hash);

    if (!success)
    {
        return gcnew String("");
    }

    return PartialHash;
}


bool NativeFile::HashBuffer(_In_ uint8_t *Buffer, _In_ size_t BufferSize, _In_ const wchar_t *HASH_ALGORITHM, _Outptr_ void **Hash, _Out_ size_t *HashSize)
{

    NTSTATUS status;
    BCRYPT_ALG_HANDLE hashAlgHandle = NULL;
    BCRYPT_HASH_HANDLE hashHandle = NULL;

    PVOID hash = NULL;
    PVOID hashObject = NULL;
    ULONG hashObjectSize = 0;
    ULONG hashSize = 0;
    ULONG querySize = 0;

    *Hash = NULL;
    *HashSize = 0;
    bool success = false;

    if (!NT_SUCCESS(status = BCryptOpenAlgorithmProvider(&hashAlgHandle, HASH_ALGORITHM, NULL, 0)))
        goto CleanupExit;

    if (!NT_SUCCESS(status = BCryptGetProperty(hashAlgHandle, BCRYPT_OBJECT_LENGTH,
        (PUCHAR)&hashObjectSize, sizeof(ULONG), &querySize, 0)))
        goto CleanupExit;

    if (!NT_SUCCESS(status = BCryptGetProperty(hashAlgHandle, BCRYPT_HASH_LENGTH, (PUCHAR)&hashSize,
        sizeof(ULONG), &querySize, 0)))
        goto CleanupExit;

    if (!(hashObject = malloc(hashObjectSize)))
        goto CleanupExit;

    if (!(hash = malloc(hashSize)))
        goto CleanupExit;

    if (!NT_SUCCESS(status = BCryptCreateHash(
        hashAlgHandle,
        &hashHandle,
        (PUCHAR)hashObject,
        hashObjectSize,
        NULL,
        0,
        0
    )))
        goto CleanupExit;

    if (!NT_SUCCESS(status = BCryptHashData(hashHandle, (PUCHAR)Buffer, (ULONG)BufferSize, 0)))
        goto CleanupExit;

    if (!NT_SUCCESS(status = BCryptFinishHash(hashHandle, (PUCHAR)hash, hashSize, 0)))
        goto CleanupExit;

    *Hash = hash;
    *HashSize = hashSize;
    success = true;

CleanupExit:

    if (!success)
    {
        if (hash)
            free(hash);
    }

    if (hashHandle)
        BCryptDestroyHash(hashHandle);

    if (hashAlgHandle)
        BCryptCloseAlgorithmProvider(hashAlgHandle, 0);

    if (hashObject)
        free(hashObject);

    return success;
}

String^ NativeFile::GetHexString(_In_ uint8_t *Buffer, _In_ size_t BufferSize)
{
    ASCIIEncoding AsciiDecoder;
    array<unsigned char> ^hexBuffer = gcnew array<unsigned char>(2 * (int)BufferSize);

    for (ULONG i = 0; i < BufferSize; i++)
    {
        char hexNumber[3] = {0};
        sprintf(hexNumber, "%02X", ((unsigned char*)Buffer)[i]);

        hexBuffer[2*i] = hexNumber[0];
        hexBuffer[2*i + 1] = hexNumber[1];
    }

    return AsciiDecoder.GetString(hexBuffer, 0, 2 * (int)BufferSize);
}
