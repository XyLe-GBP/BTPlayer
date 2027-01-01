#include "Common.h"
#include <Windows.h>

// Copy only files supplied by the update. Leave user files and the old
// installation in place until each replacement is available.
bool CopyUpdateDirectory(const std::wstring& source, const std::wstring& destination)
{
	if (!CreateDirectoryW(destination.c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS)
		return false;
	const DWORD attributes = GetFileAttributesW(destination.c_str());
	if (attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY) ||
		(attributes & FILE_ATTRIBUTE_REPARSE_POINT))
		return false;

	WIN32_FIND_DATAW entry{};
	HANDLE search = FindFirstFileW((source + L"\\*").c_str(), &entry);
	if (search == INVALID_HANDLE_VALUE) return false;

	bool copied = true;
	do {
		const std::wstring name = entry.cFileName;
		if (name == L"." || name == L"..") continue;
		const auto from = source + L"\\" + name;
		const auto to = destination + L"\\" + name;
		DWORD existing = GetFileAttributesW(to.c_str());
		if ((entry.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) ||
			(existing != INVALID_FILE_ATTRIBUTES && (existing & FILE_ATTRIBUTE_REPARSE_POINT))) {
			copied = false;
			break;
		}
		copied = (entry.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
			? CopyUpdateDirectory(from, to)
			: CopyFileW(from.c_str(), to.c_str(), FALSE) != FALSE;
		if (!copied) break;
	} while (FindNextFileW(search, &entry));

	copied = copied && GetLastError() == ERROR_NO_MORE_FILES;
	FindClose(search);
	return copied;
}
