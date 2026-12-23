// Force-included when building the FidelityFX SDK VK backend on Linux: the SDK calls a few MSVC-only CRT functions.
#pragma once
#if !defined(_WIN32)
#include <cstddef>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <cstdio>
#include <cmath>
#include <codecvt>
#include <locale>

#define __declspec(x)
#define FFX_UNUSED(x) ((void)(x))
template <typename... Args> inline int sprintf_s(char* dest, size_t size, const char* format, Args... args)
{
    return std::snprintf(dest, size, format, args...);
}
template <size_t N, typename... Args> inline int sprintf_s(char (&dest)[N], const char* format, Args... args)
{
    return std::snprintf(dest, N, format, args...);
}

template <size_t N> inline int wcscpy_s(wchar_t (&dest)[N], const wchar_t* src)
{
    std::wcsncpy(dest, src ? src : L"", N - 1);
    dest[N - 1] = 0;
    return 0;
}
inline int wcscpy_s(wchar_t* dest, size_t size, const wchar_t* src)
{
    if (!size) return 0;
    std::wcsncpy(dest, src ? src : L"", size - 1);
    dest[size - 1] = 0;
    return 0;
}
inline int strcpy_s(char* dest, size_t size, const char* src)
{
    if (!size) return 0;
    std::strncpy(dest, src ? src : "", size - 1);
    dest[size - 1] = 0;
    return 0;
}
template <size_t N> inline int strcpy_s(char (&dest)[N], const char* src) { return strcpy_s(dest, N, src); }
inline int wcstombs_s(size_t* converted, char* dest, size_t size, const wchar_t* src, size_t count)
{
    size_t limit = count < size ? count : size - 1;
    size_t n = std::wcstombs(dest, src, limit);
    if (n == (size_t)-1) n = 0;
    dest[n < size ? n : size - 1] = 0;
    if (converted) *converted = n + 1;
    return 0;
}
#ifndef _countof
#define _countof(a) (sizeof(a) / sizeof((a)[0]))
#endif
#endif
