using BambuMan.Shared;
using BambuMan.Shared.Localization;
using BambuMan.Shared.Models;
using BambuMan.Shared.Nfc;
using PCSC;
using PCSC.Exceptions;
using PCSC.Iso7816;
using PCSC.Monitoring;
using System.Text;
using LogLevel = BambuMan.Shared.Enums.LogLevel;

namespace FilamentSync.Desktop.Services;

/// <summary>
/// Cross-platform PC/SC USB NFC reader (ACR122U, ACR1252U, uTrust, etc.) working on both Linux (pcscd / libpcsclite1)
/// and Windows. Supports Bambu Lab MIFARE Classic reading, custom tag UID reading, and NTAG213/215/216 OpenSpool writing.
/// </summary>
public sealed class PcscNfcReader : IDisposable
{
    public event Action<LogLevel, string>? OnLogMessage;
    public event Action<BambuFilamentInfo>? OnBambuTagRead;
    public event Action<string>? OnCustomTagUidRead;
    public event Action<bool, string>? OnReaderStatusChanged;
    public event Action<bool, string, string?>? OnTagWriteCompleted;

    private const int RetryIntervalMs = 10000;

    private ISCardMonitor? monitor;
    private System.Timers.Timer? retryTimer;
    private OpenSpoolPayload? pendingWritePayload;

    public bool IsRunning => monitor?.Monitoring == true;
    public string ReaderSummary { get; private set; } = string.Empty;
    public bool IsWaitingToWrite => pendingWritePayload != null;

    /// <summary>Optional specific PC/SC reader name to monitor; empty/null monitors all connected readers.</summary>
    public string? PreferredReader { get; set; }

    public string[] ListAvailableReaders()
    {
        try
        {
            using var context = ContextFactory.Instance.Establish(SCardScope.System);
            return context.GetReaders() ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void BeginWriteOpenSpool(OpenSpoolPayload payload) => pendingWritePayload = payload;

    public void CancelWrite() => pendingWritePayload = null;

    public bool Start()
    {
        DisposeMonitor();

        try
        {
            using var context = ContextFactory.Instance.Establish(SCardScope.System);
            var readerNames = context.GetReaders();

            if (readerNames.Length == 0)
            {
                ReaderSummary = string.Empty;
                OnReaderStatusChanged?.Invoke(false, "No PC/SC NFC reader connected");
                RetryLater("No PC/SC smart card reader connected.");
                return false;
            }

            var targetReaders = readerNames;
            if (!string.IsNullOrWhiteSpace(PreferredReader))
            {
                var exact = readerNames.Where(r => string.Equals(r, PreferredReader.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
                if (exact.Length > 0) targetReaders = exact;
            }

            monitor = MonitorFactory.Instance.Create(SCardScope.System);
            monitor.CardInserted += MonitorOnCardInserted;
            monitor.MonitorException += MonitorOnMonitorException;
            monitor.Start(targetReaders);

            StopRetry();
            ReaderSummary = string.Join(", ", targetReaders);
            OnReaderStatusChanged?.Invoke(true, ReaderSummary);
            OnLogMessage?.Invoke(LogLevel.Success, $"Listening for NFC tags on: {ReaderSummary}");
            return true;
        }
        catch (Exception e) when (e is PCSCException or DllNotFoundException)
        {
            ReaderSummary = string.Empty;
            var msg = e is DllNotFoundException
                ? "PC/SC library missing (install libpcsclite1 & pcscd on Linux)."
                : $"PC/SC unavailable: {e.Message}";
            OnReaderStatusChanged?.Invoke(false, msg);
            RetryLater(msg);
            return false;
        }
    }

    public void Stop()
    {
        StopRetry();
        DisposeMonitor();
    }

    private void DisposeMonitor()
    {
        if (monitor == null) return;

        monitor.CardInserted -= MonitorOnCardInserted;
        monitor.MonitorException -= MonitorOnMonitorException;
        monitor.Cancel();
        monitor.Dispose();
        monitor = null;
    }

    private void RetryLater(string reason)
    {
        OnLogMessage?.Invoke(LogLevel.Warning, $"{reason} Retrying every {RetryIntervalMs / 1000}s.");

        if (retryTimer != null) return;

        retryTimer = new System.Timers.Timer(RetryIntervalMs) { AutoReset = true };
        retryTimer.Elapsed += (_, _) =>
        {
            try { Start(); }
            catch (Exception e) { OnLogMessage?.Invoke(LogLevel.Error, "PC/SC retry error: " + e.Message); }
        };
        retryTimer.Start();
    }

    private void StopRetry()
    {
        if (retryTimer == null) return;
        retryTimer.Stop();
        retryTimer.Dispose();
        retryTimer = null;
    }

    private void MonitorOnMonitorException(object sender, PCSCException exception)
    {
        OnReaderStatusChanged?.Invoke(false, exception.Message);
        RetryLater($"PC/SC reader disconnected ({exception.SCardError}).");
    }

    private void MonitorOnCardInserted(object sender, CardStatusEventArgs args)
    {
        try
        {
            using var ctx = ContextFactory.Instance.Establish(SCardScope.System);
            using var reader = ctx.ConnectReader(args.ReaderName, SCardShareMode.Shared, SCardProtocol.Any);

            using (reader.Transaction(SCardReaderDisposition.Leave))
            {
                var (uidOk, uidData) = SendCmd(reader, [0xFF, 0xCA, 0x00, 0x00, 0x00]);
                if (!uidOk || uidData == null || uidData.Length == 0)
                {
                    OnLogMessage?.Invoke(LogLevel.Error, "Could not read NFC tag UID.");
                    return;
                }

                var rawUid = Convert.ToHexString(uidData).ToUpperInvariant();

                // 1) If standalone OpenSpool write mode is active, write NDEF TLV to NTAG213/215/216 pages.
                if (pendingWritePayload != null)
                {
                    var payload = pendingWritePayload;
                    pendingWritePayload = null;
                    WriteNtagOpenSpool(reader, payload, rawUid);
                    return;
                }

                var atr = BitConverter.ToString(args.Atr);
                var isMifareClassic = atr is "3B-8F-80-01-80-4F-0C-A0-00-00-03-06-03-00-01-00-00-00-00-6A"
                    or "3B-8B-80-01-00-12-23-3F-53-65-49-44-0F-90-00-A0";

                if (!isMifareClassic)
                {
                    OnLogMessage?.Invoke(LogLevel.Information, $"Custom NFC tag tapped (UID: {rawUid})");
                    OnCustomTagUidRead?.Invoke(rawUid);
                    return;
                }

                // 2) Bambu Lab MIFARE Classic 1K tag read
                var bambuTagInfo = new BambuFilamentInfo(uidData);
                var aKeys = uidData.GetBambuAKeys();
                var bKeys = uidData.GetBambuBKeys();
                var keys = aKeys.Concat(bKeys).ToArray();

                var readStart = DateTime.UtcNow;
                var blockData = new byte[20][];

                for (var sector = 0; sector < 5; sector++)
                {
                    var blockNum = sector * 4;
                    var (loadOk, _) = SendCmd(reader, new byte[] { 0xFF, 0x82, 0x00, 0x00, 0x06 }.Concat(aKeys[sector]).ToArray());
                    var (authOk, _) = SendCmd(reader, [0xFF, 0x86, 0x00, 0x00, 0x05, 0x01, 0x00, (byte)blockNum, 0x60, 0x00]);
                    if (!loadOk || !authOk)
                    {
                        OnLogMessage?.Invoke(LogLevel.Warning, $"MIFARE Classic sector {sector} authentication failed (UID: {rawUid}).");
                        return;
                    }

                    for (var b = 0; b < 3; b++)
                    {
                        var (readOk, data) = SendCmd(reader, [0xFF, 0xB0, 0x00, (byte)blockNum, 0x10]);
                        if (!readOk || data is not { Length: 16 })
                        {
                            OnLogMessage?.Invoke(LogLevel.Warning, $"MIFARE Classic block {blockNum} read failed (UID: {rawUid}).");
                            return;
                        }
                        blockData[blockNum] = data;
                        blockNum++;
                    }
                }

                bambuTagInfo.ReadTime = (DateTime.UtcNow - readStart).TotalMilliseconds;
                bambuTagInfo.ParseData(blockData, keys, fullRead: false);

                OnLogMessage?.Invoke(LogLevel.Information, $"Bambu RFID read ({rawUid}, tray_uuid={bambuTagInfo.TrayUid})");
                OnBambuTagRead?.Invoke(bambuTagInfo);
            }
        }
        catch (Exception e) when (e is UnresponsiveCardException or RemovedCardException or ReaderUnavailableException)
        {
            // Transient tap removal; ignore.
        }
        catch (Exception e)
        {
            OnLogMessage?.Invoke(LogLevel.Error, "PC/SC card error: " + e.Message);
            if (pendingWritePayload != null)
            {
                pendingWritePayload = null;
                OnTagWriteCompleted?.Invoke(false, e.Message, null);
            }
        }
    }

    /// <summary>Writes an NFC Forum Type 2 NDEF TLV OpenSpool MIME record to an NTAG213/215/216 tag via PC/SC Update Binary.</summary>
    private void WriteNtagOpenSpool(ICardReader reader, OpenSpoolPayload payload, string rawUid)
    {
        // Read Capability Container (page 3): byte 2 * 8 = usable NDEF memory bytes (NTAG213=144, NTAG215=496/504, NTAG216=872/888).
        var (ccOk, cc) = SendCmd(reader, [0xFF, 0xB0, 0x00, 0x03, 0x04]);
        var capacityBytes = ccOk && cc is { Length: >= 4 } && cc[0] == 0xE1 ? cc[2] * 8 : 0;

        var tlv = BuildOpenSpoolTlv(payload);
        if (capacityBytes > 0 && tlv.Length > capacityBytes)
        {
            OnTagWriteCompleted?.Invoke(false, L.T("tag.too_small", capacityBytes, tlv.Length), rawUid);
            return;
        }

        // Pad to 4-byte NTAG pages and write starting at user memory page 4.
        var paddedLen = ((tlv.Length + 3) / 4) * 4;
        var buffer = new byte[paddedLen];
        Array.Copy(tlv, buffer, tlv.Length);

        for (var offset = 0; offset < buffer.Length; offset += 4)
        {
            var page = (byte)(4 + offset / 4);
            var cmd = new byte[] { 0xFF, 0xD6, 0x00, page, 0x04, buffer[offset], buffer[offset + 1], buffer[offset + 2], buffer[offset + 3] };
            var (ok, _) = SendCmd(reader, cmd);
            if (!ok)
            {
                OnTagWriteCompleted?.Invoke(false, L.T("tag.not_writable"), rawUid);
                return;
            }
        }

        OnTagWriteCompleted?.Invoke(true, L.T("tag.written_only", rawUid), rawUid);
    }

    public static byte[] BuildOpenSpoolTlv(OpenSpoolPayload payload)
    {
        var typeBytes = Encoding.ASCII.GetBytes(OpenSpoolTagHelper.MimeType);
        var jsonBytes = Encoding.UTF8.GetBytes(OpenSpoolTagHelper.SerializeJson(payload));

        using var ndef = new MemoryStream();
        if (jsonBytes.Length < 256)
        {
            ndef.WriteByte(0xD2); // MB=1, ME=1, SR=1, TNF=MIME (0x02)
            ndef.WriteByte((byte)typeBytes.Length);
            ndef.WriteByte((byte)jsonBytes.Length);
        }
        else
        {
            ndef.WriteByte(0xC2); // MB=1, ME=1, SR=0, TNF=MIME (0x02)
            ndef.WriteByte((byte)typeBytes.Length);
            var len = BitConverter.GetBytes(jsonBytes.Length);
            if (BitConverter.IsLittleEndian) Array.Reverse(len);
            ndef.Write(len);
        }
        ndef.Write(typeBytes);
        ndef.Write(jsonBytes);

        var ndefBytes = ndef.ToArray();
        using var tlv = new MemoryStream();
        tlv.WriteByte(0x03); // NDEF Message TLV
        if (ndefBytes.Length < 0xFF)
        {
            tlv.WriteByte((byte)ndefBytes.Length);
        }
        else
        {
            tlv.WriteByte(0xFF);
            tlv.WriteByte((byte)(ndefBytes.Length >> 8));
            tlv.WriteByte((byte)(ndefBytes.Length & 0xFF));
        }
        tlv.Write(ndefBytes);
        tlv.WriteByte(0xFE); // Terminator TLV
        return tlv.ToArray();
    }

    private static (bool ok, byte[]? data) SendCmd(ICardReader reader, byte[] command)
    {
        var receiveBuffer = new byte[256];
        var bytesReceived = reader.Transmit(SCardPCI.GetPci(reader.Protocol), command, command.Length, new SCardPCI(), receiveBuffer, receiveBuffer.Length);
        var responseApdu = new ResponseApdu(receiveBuffer, bytesReceived, IsoCase.Case2Short, reader.Protocol);
        var ok = responseApdu.SW1 == 0x90 && responseApdu.SW2 == 0x00;
        return (ok, responseApdu.HasData ? responseApdu.GetData() : null);
    }

    public void Dispose() => Stop();
}
