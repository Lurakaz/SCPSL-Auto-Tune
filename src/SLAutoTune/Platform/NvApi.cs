using System.Runtime.InteropServices;

namespace SLAutoTune.Platform;

/// <summary>
/// Minimal NVAPI driver-settings (DRS) access: read/write a DWORD setting on the base profile.
/// Used for "Shader Cache Size" (setting 0x00AC8497; 0xFFFFFFFF = Unlimited).
/// </summary>
public static unsafe class NvApi
{
    public const uint ShaderCacheSizeSetting = 0x00AC8497;
    public const uint Unlimited = 0xFFFFFFFF;

    private const int NVAPI_OK = 0;
    private const int NVAPI_SETTING_NOT_FOUND = -160;
    private const int SettingStructSize = 12320;               // NVDRS_SETTING_V1
    private const uint SettingVersion = SettingStructSize | (1u << 16);
    private const int OffSettingId = 4100;
    private const int OffSettingType = 4104;
    private const int OffLocation = 4108;
    private const int OffIsPredefinedValid = 4116;
    private const int OffPredefinedU32 = 4120;
    private const int OffCurrentU32 = 8220;

    private static IntPtr _lib;
    private static delegate* unmanaged[Cdecl]<uint, IntPtr> _query;
    private static bool _initialized;

    private static IntPtr Q(uint id) => _query == null ? IntPtr.Zero : _query(id);

    public static bool TryInitialize(out string error)
    {
        error = "";
        if (_initialized) return true;
        if (!NativeLibrary.TryLoad("nvapi64.dll", out _lib))
        {
            error = "nvapi64.dll not found (no NVIDIA driver)";
            return false;
        }
        if (!NativeLibrary.TryGetExport(_lib, "nvapi_QueryInterface", out var qi))
        {
            error = "nvapi_QueryInterface missing";
            return false;
        }
        _query = (delegate* unmanaged[Cdecl]<uint, IntPtr>)qi;
        var init = (delegate* unmanaged[Cdecl]<int>)Q(0x0150E828);
        if (init == null) { error = "NvAPI_Initialize missing"; return false; }
        int rc = init();
        if (rc != NVAPI_OK) { error = $"NvAPI_Initialize failed ({rc})"; return false; }
        _initialized = true;
        return true;
    }

    public sealed record SettingValue(bool Found, uint Current, uint? Predefined, int Location);

    private static int WithBaseProfile(bool save, Func<IntPtr, IntPtr, int> action)
    {
        var create = (delegate* unmanaged[Cdecl]<IntPtr*, int>)Q(0x0694D52E);
        var load = (delegate* unmanaged[Cdecl]<IntPtr, int>)Q(0x375DBD6B);
        var getBase = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, int>)Q(0xDA8466A0);
        var saveFn = (delegate* unmanaged[Cdecl]<IntPtr, int>)Q(0xFCBC7E14);
        var destroy = (delegate* unmanaged[Cdecl]<IntPtr, int>)Q(0xDAD9CFF8);
        if (create == null || load == null || getBase == null || destroy == null || saveFn == null) return -3;
        IntPtr session;
        int rc = create(&session);
        if (rc != NVAPI_OK) return rc;
        try
        {
            rc = load(session);
            if (rc != NVAPI_OK) return rc;
            IntPtr profile;
            rc = getBase(session, &profile);
            if (rc != NVAPI_OK) return rc;
            rc = action(session, profile);
            if (rc == NVAPI_OK && save) rc = saveFn(session);
            return rc;
        }
        finally
        {
            destroy(session);
        }
    }

    public static SettingValue? Read(uint settingId, out string error)
    {
        error = "";
        if (!TryInitialize(out error)) return null;
        var get = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, byte*, int>)Q(0x73BF8338);
        if (get == null) { error = "NvAPI_DRS_GetSetting missing"; return null; }
        SettingValue? result = null;
        int rc = WithBaseProfile(save: false, (s, p) =>
        {
            byte* buf = (byte*)NativeMemory.AllocZeroed(SettingStructSize);
            try
            {
                *(uint*)buf = SettingVersion;
                int r = get(s, p, settingId, buf);
                if (r == NVAPI_SETTING_NOT_FOUND)
                {
                    result = new SettingValue(false, 0, null, -1);
                    return NVAPI_OK;
                }
                if (r != NVAPI_OK) return r;
                uint current = *(uint*)(buf + OffCurrentU32);
                bool predefValid = *(uint*)(buf + OffIsPredefinedValid) != 0;
                result = new SettingValue(true, current, predefValid ? *(uint*)(buf + OffPredefinedU32) : null, *(int*)(buf + OffLocation));
                return NVAPI_OK;
            }
            finally
            {
                NativeMemory.Free(buf);
            }
        });
        if (rc != NVAPI_OK) error = $"NVAPI DRS error {rc}";
        return result;
    }

    public static bool WriteDword(uint settingId, uint value, out string error)
    {
        error = "";
        if (!TryInitialize(out error)) return false;
        var set = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, byte*, int>)Q(0x577DD202);
        if (set == null) { error = "NvAPI_DRS_SetSetting missing"; return false; }
        int rc = WithBaseProfile(save: true, (s, p) =>
        {
            byte* buf = (byte*)NativeMemory.AllocZeroed(SettingStructSize);
            try
            {
                *(uint*)buf = SettingVersion;
                *(uint*)(buf + OffSettingId) = settingId;
                *(uint*)(buf + OffSettingType) = 0; // NVDRS_DWORD_TYPE
                *(uint*)(buf + OffCurrentU32) = value;
                return set(s, p, buf);
            }
            finally
            {
                NativeMemory.Free(buf);
            }
        });
        if (rc != NVAPI_OK) { error = $"NVAPI DRS write error {rc}"; return false; }
        var check = Read(settingId, out _);
        if (check is not { Found: true } || check.Current != value) { error = "value did not read back"; return false; }
        return true;
    }

    /// <summary>Removes the user override so the driver default applies again.</summary>
    public static bool DeleteSetting(uint settingId, out string error)
    {
        error = "";
        if (!TryInitialize(out error)) return false;
        var del = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, int>)Q(0xE4A26362);
        if (del == null) { error = "NvAPI_DRS_DeleteProfileSetting missing"; return false; }
        int rc = WithBaseProfile(save: true, (s, p) =>
        {
            int r = del(s, p, settingId);
            return r == NVAPI_SETTING_NOT_FOUND ? NVAPI_OK : r;
        });
        if (rc != NVAPI_OK) { error = $"NVAPI DRS delete error {rc}"; return false; }
        return true;
    }

    public static string DescribeShaderCache(SettingValue? v) => v switch
    {
        null => "unknown",
        { Found: false } => "driver default",
        { Current: Unlimited } => "Unlimited",
        { Current: 0 } => "disabled",
        var x => $"{x.Current} MB",
    };
}
