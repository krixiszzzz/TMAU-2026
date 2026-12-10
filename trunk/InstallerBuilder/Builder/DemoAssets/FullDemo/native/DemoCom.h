#pragma once
#include <windows.h>
#include <unknwn.h>

// Separate identities allow both architectures to be exercised independently.
#ifdef _WIN64
inline constexpr CLSID DemoClassId = { 0x719c4363, 0x8e93, 0x4866, { 0xb0, 0x41, 0x69, 0x3e, 0xc8, 0xf5, 0x6a, 0xa1 } };
inline constexpr wchar_t DemoClassKey[] = L"SOFTWARE\\Classes\\CLSID\\{719C4363-8E93-4866-B041-693EC8F56AA1}";
#else
inline constexpr CLSID DemoClassId = { 0x80f1a868, 0x2ccf, 0x4663, { 0x85, 0x78, 0x0e, 0x2a, 0xe1, 0xd5, 0x7a, 0x26 } };
inline constexpr wchar_t DemoClassKey[] = L"SOFTWARE\\Classes\\CLSID\\{80F1A868-2CCF-4663-8578-0E2AE1D57A26}";
#endif
