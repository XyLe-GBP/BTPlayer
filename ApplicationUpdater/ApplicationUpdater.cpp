#include "Common.h"
#include <Windows.h>
#include <shellapi.h>
#include <shlwapi.h>
#include <fstream>

#pragma comment(lib, "Shlwapi.lib")

using namespace std;

// The app has already extracted the package into a unique subdirectory.
// The destination is always the installation containing this staging folder.
static int Fail(const wchar_t* message)
{
	MessageBoxW(nullptr, message, L"BTPlayer Update", MB_ICONWARNING);
	return 1;
}

int wmain(int argc, wchar_t** argv)
{
	if (argc != 4) return Fail(L"Start the update from BTPlayer.");
	const wstring id = argv[1];
	const wstring kind = argv[2];
	if (id.length() != 32 || id.find_first_not_of(L"0123456789abcdef") != wstring::npos ||
		(kind != L"release" && kind != L"release-portable"))
		return Fail(L"Invalid update information.");

	wchar_t path[MAX_PATH]{};
	const DWORD length = GetModuleFileNameW(nullptr, path, MAX_PATH);
	if (!length || length >= MAX_PATH || !PathRemoveFileSpecW(path))
		return Fail(L"Cannot locate the updater.");

	const wstring stage = path;
	if (PathFindFileNameW(path) != L".btplayer-update-" + id || !PathRemoveFileSpecW(path))
		return Fail(L"Unexpected staging directory.");

	const wstring app = path;
	const wstring exe = app + L"\\BTPlayer.exe";
	const wstring source = stage + L"\\" + kind;
	if (!PathFileExistsW(exe.c_str()) ||
		!PathFileExistsW((source + L"\\BTPlayer.exe").c_str()) ||
		!PathFileExistsW((source + L"\\res\\updater.exe").c_str()))
		return Fail(L"Incomplete installation or update package.");

	// Wait only for the BTPlayer instance that launched this helper.
	DWORD pid = wcstoul(argv[3], nullptr, 10);
	if (pid == 0) return Fail(L"Invalid application process.");
	HANDLE process = OpenProcess(SYNCHRONIZE, FALSE, pid);
	if (process) {
		DWORD result = WaitForSingleObject(process, 30000);
		CloseHandle(process);
		if (result != WAIT_OBJECT_0) return Fail(L"BTPlayer is still running.");
	}
	else if (GetLastError() != ERROR_INVALID_PARAMETER) {
		return Fail(L"Cannot confirm BTPlayer has closed.");
	}

	if (!CopyUpdateDirectory(source, app))
		return Fail(L"Could not copy all update files. The staged files were retained.");

	wofstream marker((app + L"\\updated.dat").c_str());
	marker << id << endl;
	marker.close();
	if (!marker) return Fail(L"Could not save the update result.");

	if (reinterpret_cast<INT_PTR>(ShellExecuteW(nullptr, L"open", exe.c_str(),
		nullptr, app.c_str(), SW_SHOWNORMAL)) <= 32)
		return Fail(L"Update installed. Please restart BTPlayer.");
	return 0;
}
