using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace VibeMeter.Providers.Google;

/// <summary>
/// Reads the quota summary from the locally-running Antigravity language server
/// (<c>agy.exe</c>) rather than from Google's Cloud Code backend.
/// </summary>
/// <remarks>
/// <para>
/// The IDE's usage panel routes its quota calls through this process, and its
/// <c>RetrieveUserQuotaSummary</c> returns a superset of what
/// <see cref="GoogleApiClient.RetrieveUserQuotaSummaryAsync"/> serves directly: beyond the
/// "Gemini Models" and "Claude and GPT models" windowed groups it appends model-scoped
/// pools that Google does not publish on the Cloud Code surface at all — observed
/// 06/11/2026 as a third group, "Gemini 4 Argon" (<c>gemini-argon-wtu-weekly</c>), the
/// scoped weekly pool that on Pro plans is the binding limit for Argon usage.
/// </para>
/// <para>
/// <b>Discovery.</b> The hub is a loopback HTTP server whose port and CSRF token exist
/// only on <c>agy.exe</c>'s command line (<c>--hub-port=</c>, <c>--csrf_token=</c>) and
/// in no persisted file, so they are read from the process via a PEB walk
/// (<c>NtQueryInformationProcess</c> + <c>ReadProcessMemory</c>, x64 Windows only).
/// Requests carry the token in the <c>x-codeium-csrf-token</c> header; any other name
/// draws a 401. Calls are Connect-protocol JSON POSTs to
/// <c>exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary</c>.
/// </para>
/// <para>
/// <b>Failure is normal.</b> The IDE may be closed, the process may be inaccessible, or
/// the RPC shape may change. Every failure path returns <see langword="null"/> and the
/// provider falls back to the direct Cloud Code call, which serves the two main groups.
/// </para>
/// </remarks>
internal static class AntigravityHub
{
    private const string Route = "exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary";
    private const string CsrfHeader = "x-codeium-csrf-token";

    private static readonly Regex HubPortRegex =
        new(@"--hub-port=(\d+)", RegexOptions.Compiled);
    private static readonly Regex CsrfTokenRegex =
        new(@"--csrf_token=([0-9a-fA-F-]{8,})", RegexOptions.Compiled);

    /// <summary>
    /// Fetches the quota summary from a running Antigravity language server, or returns
    /// <see langword="null"/> when there is no reachable hub (IDE closed, unsupported
    /// platform, or any request/parse failure).
    /// </summary>
    public static async Task<GoogleQuotaSummary?> TryFetchQuotaSummaryAsync()
    {
        (int Port, string Csrf)? hub = DiscoverHub();
        if (hub is not { } h) return null;

        try
        {
            using var request = new System.Net.Http.HttpRequestMessage(
                HttpMethod.Post, $"http://127.0.0.1:{h.Port}/{Route}");
            request.Headers.TryAddWithoutValidation(CsrfHeader, h.Csrf);
            request.Content = new StringContent("{}", null, "application/json");

            using var httpClient = new System.Net.Http.HttpClient();
            using var response = await httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            // Connect-protocol unary responses wrap the message in "response".
            var root = doc.RootElement.ValueKind == JsonValueKind.Object &&
                       doc.RootElement.TryGetProperty("response", out var inner) &&
                       inner.ValueKind == JsonValueKind.Object
                ? inner
                : doc.RootElement;
            return GoogleResponseParser.ParseQuotaSummary(root);
        }
        catch
        {
            // No hub, wrong shape, refused connection — the fallback covers it.
            return null;
        }
    }

    /// <summary>
    /// Scans for a running <c>agy.exe</c> and extracts its hub port and CSRF token from
    /// the command line. Returns <see langword="null"/> off Windows/x64 or when no hub
    /// process is found.
    /// </summary>
    internal static (int Port, string Csrf)? DiscoverHub()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem) return null;

        foreach (var process in Process.GetProcessesByName("agy"))
        {
            using (process)
            {
                string? commandLine = TryGetCommandLine(process.Id);
                if (commandLine is null) continue;

                var port = HubPortRegex.Match(commandLine);
                var csrf = CsrfTokenRegex.Match(commandLine);
                if (port.Success && csrf.Success)
                {
                    return (int.Parse(port.Groups[1].Value), csrf.Groups[1].Value);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Reads another process's command line via a PEB walk. Deliberately avoids WMI so
    /// this platform-neutral project needs no extra package; x64 targets only — anything
    /// else yields <see langword="null"/>.
    /// </summary>
    internal static string? TryGetCommandLine(int processId)
    {
        const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const int PROCESS_VM_READ = 0x0010;
        const int ProcessBasicInformation = 0;

        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, false, processId);
        if (handle == IntPtr.Zero) return null;

        try
        {
            var pbi = new PROCESS_BASIC_INFORMATION();
            int status = NtQueryInformationProcess(
                handle, ProcessBasicInformation, ref pbi, pbi.Size, IntPtr.Zero);
            if (status != 0 || pbi.PebBaseAddress == IntPtr.Zero) return null;

            // PEB x64: ProcessParameters pointer at offset 0x20.
            var pointerBytes = new byte[8];
            if (!TryReadBytes(handle, pbi.PebBaseAddress + 0x20, pointerBytes))
            {
                return null;
            }
            ulong paramsPtr = BitConverter.ToUInt64(pointerBytes);
            if (paramsPtr == 0) return null;

            // RTL_USER_PROCESS_PARAMETERS x64: CommandLine UNICODE_STRING at 0x70 —
            // {USHORT Length; USHORT MaximumLength; pad; WCHAR* Buffer at 0x78}.
            var unicodeString = new byte[16];
            if (!TryReadBytes(handle, (IntPtr)paramsPtr + 0x70, unicodeString))
            {
                return null;
            }

            int length = BitConverter.ToUInt16(unicodeString, 0);
            ulong buffer = BitConverter.ToUInt64(unicodeString, 8);
            if (length <= 0 || length > 32768 || buffer == 0) return null;

            var bytes = new byte[length];
            if (!TryReadBytes(handle, (IntPtr)buffer, bytes))
            {
                return null;
            }
            return Encoding.Unicode.GetString(bytes);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool TryReadBytes(IntPtr process, IntPtr baseAddress, byte[] buffer)
    {
        var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            return ReadProcessMemory(process, baseAddress, pinned.AddrOfPinnedObject(),
                (IntPtr)buffer.Length, out _);
        }
        finally
        {
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2;
        public IntPtr Reserved3;
        public IntPtr UniqueProcessId;
        public IntPtr Reserved4;

        public int Size => Marshal.SizeOf<PROCESS_BASIC_INFORMATION>();
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass,
        ref PROCESS_BASIC_INFORMATION processInformation, int processInformationLength,
        IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr process, IntPtr baseAddress, IntPtr buffer, IntPtr size, out IntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
