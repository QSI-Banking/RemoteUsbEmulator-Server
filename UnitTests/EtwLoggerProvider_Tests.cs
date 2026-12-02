// SPDX-FileCopyrightText: 2026 QSI Banking
//
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics.Tracing;

namespace UnitTests;

[TestClass]
sealed class EtwLoggerProvider_Tests
{
    /// <summary>
    /// The event manifest uses the GUID that .NET derives from the provider name; the logger must use the same one.
    /// </summary>
    [TestMethod]
    public void ProviderGuid_MatchesManifest()
    {
        using var eventSource = new EventSource("qsiusbd");
        Assert.AreEqual(eventSource.Guid, EtwLoggerProvider.ProviderGuid);
    }
}
