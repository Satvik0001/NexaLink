using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NexaLink.Security;
using NexaLink.SharedProtocol;
using NexaLink.WindowsHost.Services;
using QRCoder;

namespace NexaLink.WindowsHost.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly HostOrchestrator _orchestrator;
    private readonly DispatcherTimer _uiTimer;
    private DateTimeOffset _pairingExpiresUtc;

    [ObservableProperty] private string _selectedNav = "Dashboard";
    [ObservableProperty] private string _hostStatus = "Idle";
    [ObservableProperty] private string _authorizedPhoneName = "None";
    [ObservableProperty] private string _hotspotStatus = "Checking...";
    [ObservableProperty] private string _bluetoothStatus = "Idle";
    [ObservableProperty] private string _localEndpoint = "Not bound";
    [ObservableProperty] private string _trustStatus = "Zero-Trust Ready";
    [ObservableProperty] private string _sessionDuration = "00:00:00";
    [ObservableProperty] private string _videoStatus = "Inactive";
    [ObservableProperty] private string _audioStatus = "Inactive";
    [ObservableProperty] private string _resolutionText = "—";
    [ObservableProperty] private string _fpsText = "0.0";
    [ObservableProperty] private string _bitrateText = "0 kbps";
    [ObservableProperty] private string _latencyText = "— ms";
    [ObservableProperty] private string _cpuText = "0%";
    [ObservableProperty] private string _memoryText = "0 MB";

    [ObservableProperty] private bool _isHosting;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isPairingVisible;
    [ObservableProperty] private BitmapImage? _qrCodeImage;
    [ObservableProperty] private string _pairingCountdown = "60s";
    [ObservableProperty] private bool _isSasConfirmVisible;
    [ObservableProperty] private string _pendingSasCode = "";
    [ObservableProperty] private string _pendingDeviceName = "";

    [ObservableProperty] private bool _isSessionApprovalVisible;
    [ObservableProperty] private string _incomingDeviceName = "";

    [ObservableProperty] private string _keyProviderText = "";
    [ObservableProperty] private bool _convenienceModeEnabled;

    public ObservableCollection<TrustedDeviceRecord> TrustedDevices { get; } = new();
    public ObservableCollection<DiagnosticLogEntry> Logs { get; } = new();

    public MainViewModel()
    {
        _orchestrator = new HostOrchestrator();
        KeyProviderText = $"{_orchestrator.Identity.KeyStorageProvider} (FP: {_orchestrator.Identity.Fingerprint[..12]}...)";

        _orchestrator.OnHostStatusChanged += () => System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            RefreshTrustedDevices();
            RefreshStatus();
        });
        _orchestrator.OnStatsUpdated += stats => System.Windows.Application.Current?.Dispatcher.Invoke(() => ApplyStats(stats));
        _orchestrator.OnPairingConfirmationRequired += (name, sas) =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                PendingDeviceName = name;
                PendingSasCode = sas;
                IsSasConfirmVisible = true;
            });
        _orchestrator.OnSessionApprovalRequired += name =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                IncomingDeviceName = name;
                IsSessionApprovalVisible = true;
            });

        _orchestrator.Logger.OnEntryAdded += entry =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                Logs.Insert(0, entry);
                while (Logs.Count > 100) Logs.RemoveAt(Logs.Count - 1);
            });

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => OnTick();
        _uiTimer.Start();

        RefreshTrustedDevices();
        RefreshStatus();
    }

    [RelayCommand]
    private void Navigate(string section) => SelectedNav = section;

    [RelayCommand]
    private void StartHosting()
    {
        if (!_orchestrator.StartHosting(out var diag))
        {
            HotspotStatus = diag;
        }
        RefreshStatus();
    }

    [RelayCommand]
    private void StopHosting()
    {
        _orchestrator.StopHosting();
        RefreshStatus();
    }

    [RelayCommand]
    private void DisconnectSession()
    {
        _orchestrator.EmergencyDisconnect("User clicked Disconnect.");
        RefreshStatus();
    }

    [RelayCommand]
    private void StartPairing()
    {
        var qr = _orchestrator.GeneratePairingQr(out var err);
        if (qr is null)
        {
            HotspotStatus = err;
            return;
        }

        string json = ProtocolSerializer.Serialize(qr);
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(json, QRCodeGenerator.ECCLevel.M);
        using var pngQr = new PngByteQRCode(data);
        byte[] pngBytes = pngQr.GetGraphic(8);

        var bmp = new BitmapImage();
        using (var ms = new MemoryStream(pngBytes))
        {
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
        }
        bmp.Freeze();

        QrCodeImage = bmp;
        _pairingExpiresUtc = DateTimeOffset.FromUnixTimeSeconds(qr.ExpiresAtUnixSeconds);
        IsSasConfirmVisible = false;
        IsPairingVisible = true;
        RefreshStatus();
    }

    [RelayCommand]
    private void ClosePairing() => IsPairingVisible = false;

    [RelayCommand]
    private void ConfirmSas()
    {
        _orchestrator.ConfirmPendingPairing(true);
        IsSasConfirmVisible = false;
        IsPairingVisible = false;
        RefreshTrustedDevices();
    }

    [RelayCommand]
    private void RejectSas()
    {
        _orchestrator.ConfirmPendingPairing(false);
        IsSasConfirmVisible = false;
        IsPairingVisible = false;
    }

    [RelayCommand]
    private void ApproveSession()
    {
        IsSessionApprovalVisible = false;
        _orchestrator.ApprovePendingSession(true);
    }

    [RelayCommand]
    private void DenySession()
    {
        IsSessionApprovalVisible = false;
        _orchestrator.ApprovePendingSession(false);
    }

    [RelayCommand]
    private void RevokeDevice(string deviceId)
    {
        _orchestrator.TrustedStore.RevokeDevice(deviceId);
        if (IsConnected)
            _orchestrator.EmergencyDisconnect("Active trusted device was revoked.");
        RefreshTrustedDevices();
    }

    partial void OnConvenienceModeEnabledChanged(bool value)
    {
        _orchestrator.SetConvenienceMode(value, 15);
    }

    public void TriggerEmergencyHotkey() => _orchestrator.EmergencyDisconnect("Emergency hotkey Ctrl+Alt+F12 pressed.");

    private void RefreshTrustedDevices()
    {
        TrustedDevices.Clear();
        foreach (var d in _orchestrator.TrustedStore.GetDevices())
            TrustedDevices.Add(d);
    }

    private void ApplyStats(PerformanceStatsPacket stats)
    {
        ResolutionText = $"{stats.Width}x{stats.Height}";
        FpsText = $"{stats.Fps:F1} FPS";
        BitrateText = $"{stats.VideoBitrateKbps + stats.AudioBitrateKbps:F0} kbps";
        LatencyText = $"{stats.MeasuredEncodeMs:F1} ms enc";
        MemoryText = $"{stats.HostMemoryMb:F0} MB";
    }

    private void OnTick()
    {
        if (IsPairingVisible)
        {
            var rem = (_pairingExpiresUtc - DateTimeOffset.UtcNow).TotalSeconds;
            PairingCountdown = rem > 0 ? $"{rem:F0}s remaining" : "Expired";
            if (rem <= 0) IsPairingVisible = false;
        }

        if (_orchestrator.SessionStartedUtc is { } start)
        {
            var dur = DateTimeOffset.UtcNow - start;
            SessionDuration = dur.ToString(@"hh\:mm\:ss");
        }
        else
        {
            SessionDuration = "00:00:00";
        }

        var proc = Process.GetCurrentProcess();
        MemoryText = $"{proc.WorkingSet64 / (1024.0 * 1024.0):F0} MB";
        BluetoothStatus = _orchestrator.BleAuth.StatusMessage;
    }

    private void RefreshStatus()
    {
        IsHosting = _orchestrator.IsHosting;
        IsConnected = _orchestrator.StateMachine.State == ConnectionState.Connected;
        HostStatus = _orchestrator.StateMachine.State.ToString();
        AuthorizedPhoneName = _orchestrator.ActivePeerName;
        var bound = _orchestrator.NetworkGuard.ActiveBoundInterface;
        if (bound is not null)
        {
            HotspotStatus = $"Bound ({bound.InterfaceName})";
            LocalEndpoint = $"{bound.LocalIpAddress}:{ProtocolConstants.DefaultSignalingPort}";
        }
        else
        {
            HotspotStatus = "Not bound to hotspot";
            LocalEndpoint = "—";
        }
        VideoStatus = IsConnected ? "DXGI + H.264 Active" : "Idle";
        AudioStatus = IsConnected ? "WASAPI + Opus Active" : "Idle";
    }

    public void Dispose()
    {
        _uiTimer.Stop();
        _orchestrator.Dispose();
    }
}
