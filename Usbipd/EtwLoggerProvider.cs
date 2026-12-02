// SPDX-FileCopyrightText: 2026 Frans van Dorsselaer
//
// SPDX-License-Identifier: GPL-3.0-only

using Windows.Win32;
using Windows.Win32.System.Diagnostics.Etw;

namespace Usbipd;

[ProviderAlias("Etw")]
sealed class EtwLoggerProvider : ILoggerProvider
{
    /// <summary>
    /// Derived from the provider name "qsiusbd" (https://learn.microsoft.com/en-us/windows/win32/etw/guid-generation-algorithm).
    /// It must match the event manifest, which Win32ResourceGenerator computes from the same name; with a different GUID the
    /// events reach no log.
    /// </summary>
    internal static readonly Guid ProviderGuid = new("{37F1C661-AFC5-5416-3F82-F0E566C03D13}");

    REGHANDLE RegistrationHandle;

    public EtwLoggerProvider()
    {
        unsafe // DevSkim: ignore DS172412
        {
            var result = PInvoke.EventRegister(ProviderGuid, null, null, out RegistrationHandle);
            if (result != 0)
            {
                RegistrationHandle = default;
            }
        }
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new EtwLogger(RegistrationHandle);
    }

    bool IsDisposed;
    public void Dispose()
    {
        if (!IsDisposed)
        {
            if (RegistrationHandle != default)
            {
                unsafe // DevSkim: ignore DS172412
                {
                    _ = PInvoke.EventUnregister(RegistrationHandle);
                    RegistrationHandle = default;
                }
            }
            IsDisposed = true;
        }
    }
}
