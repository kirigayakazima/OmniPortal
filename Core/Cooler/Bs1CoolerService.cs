using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace OmniPortal.Core.Cooler;

public readonly record struct Bs1Snapshot(
    bool Enabled,
    bool Connected,
    bool Connecting,
    ulong BluetoothAddress,
    string StatusText,
    int CurrentRpm,
    int TargetRpm,
    int Mode,          // -1=unknown, 0=stopped, 1..4=gear 1..4, 5=smart(PC-driven)
    bool? AutoStart,   // null=unknown, true=on, false=off
    bool? RgbOn);      // null=unknown, true=on, false=off

/// <summary>
/// Zero-NuGet, zero-driver native Windows BLE controller for Flydigi BS1 Laptop Cooling Pad.
/// Replaces the 165 MB RAM / 119 MB VRAM FlydigiSpaceStation &amp; Feizhi Virtual Keyboard driver.
/// Wire protocol (verified via Vasysik/flydigi-rework &amp; phoseinq/flydigi-bs1-controller):
///   Service 0xFFF0 | Write 0xFFF2 (WriteWithoutResponse) | Notify 0xFFF1
///   Frame: [0x5A, 0xA5, cmd, 2+payloadLen, payload..., sum8(cmd..payload)]
/// </summary>
public sealed class Bs1CoolerService : IDisposable
{
    public const string DeviceName = "Flydigi BS1";
    public const int MinSmartRpm = 1300;
    public const int MaxSmartRpm = 3000;

    private static readonly Guid ServiceUuid = Uuid(0xFFF0);
    private static readonly Guid WriteUuid = Uuid(0xFFF2);
    private static readonly Guid NotifyUuid = Uuid(0xFFF1);
    private static Guid Uuid(ushort s) => new($"0000{s:x4}-0000-1000-8000-00805f9b34fb");
    private static readonly TimeSpan GattTimeout = TimeSpan.FromSeconds(10);

    private static class Cmd
    {
        public const byte IsOpen = 0x02;
        public const byte OpenDevice = 0x05;
        public const byte ManualGear = 0x08;
        public const byte AutoStart = 0x0C;
        public const byte SetSpeed = 0x21;
        public const byte Consult = 0x22;
        public const byte StartSmart = 0x23;
        public const byte EndSmart = 0x24;
        public const byte DeviceMode = 0x25;
        public const byte RgbIsOn = 0x45;
        public const byte RgbOnOff = 0x46;
        public const byte Pulse = 0xEF;
    }

    private readonly AppConfig _config;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly SemaphoreSlim _connLock = new(1, 1);

    private BluetoothLEAdvertisementWatcher? _watcher;
    private BluetoothLEDevice? _dev;
    private GattSession? _session;
    private GattDeviceService? _service;
    private GattCharacteristic? _writeChar;
    private GattCharacteristic? _notifyChar;

    private TaskCompletionSource<byte[]>? _pending;
    private byte _pendingCmd;
    private int _silentCommands;
    private int _lastSentSmartRpm = -1;
    private long _lastConnectAttemptTick;

    private volatile bool _enabled;
    private volatile bool _connected;
    private volatile bool _connecting;
    private volatile bool _disposed;
    private ulong _address;
    private int _currentRpm;
    private int _targetRpm;
    private int _mode = -1;
    private bool? _autoStart;
    private bool? _rgbOn;
    private string _statusText = "未连接（等待 BS1 广播）";

    public event Action<Bs1Snapshot>? StateChanged;

    public Bs1CoolerService(AppConfig config)
    {
        _config = config;
        _enabled = config.Bs1Enabled;
        _address = config.Bs1BluetoothAddress;
    }

    public bool IsConnected => _connected;

    public Bs1Snapshot GetSnapshot() => new(
        _enabled,
        _connected,
        _connecting,
        _address,
        _statusText,
        _currentRpm,
        _targetRpm,
        _mode,
        _autoStart,
        _rgbOn);

    public static byte[] BuildFrame(byte cmd, ReadOnlySpan<byte> payload)
    {
        var f = new byte[5 + payload.Length];
        f[0] = 0x5A;
        f[1] = 0xA5;
        f[2] = cmd;
        f[3] = (byte)(2 + payload.Length);
        payload.CopyTo(f.AsSpan(4));
        byte sum = 0;
        for (int i = 2; i < f.Length - 1; i++) sum += f[i];
        f[^1] = sum;
        return f;
    }

    public void Start()
    {
        if (_disposed || !_enabled) return;
        StartWatcher();
        if (_address != 0)
            _ = TryConnectAsync();
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        _config.Bs1Enabled = enabled;
        _config.Save();

        if (!enabled)
        {
            StopWatcher();
            DropConnection();
            _statusText = "已停用";
            NotifyState();
        }
        else
        {
            _statusText = _address != 0 ? "正在连接 BS1..." : "正在扫描 Flydigi BS1...";
            NotifyState();
            Start();
        }
    }

    public void TriggerReconnect()
    {
        if (_disposed) return;
        if (!_enabled) SetEnabled(true);
        _lastConnectAttemptTick = 0;
        DropConnection();
        StartWatcher();
        _ = TryConnectAsync();
    }

    public void StartWatcher()
    {
        if (_disposed || _watcher != null) return;
        try
        {
            var w = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active
            };
            w.Received += OnAdvertisementReceived;
            w.Start();
            _watcher = w;
            if (!_connected && !_connecting)
            {
                _statusText = _address != 0 ? "正在搜索已记忆 BS1..." : "正在扫描 Flydigi BS1...";
                NotifyState();
            }
        }
        catch (Exception ex)
        {
            _statusText = $"蓝牙不可用：{ex.Message}";
            NotifyState();
        }
    }

    private void StopWatcher()
    {
        var w = _watcher;
        _watcher = null;
        if (w != null)
        {
            try
            {
                w.Received -= OnAdvertisementReceived;
                w.Stop();
            }
            catch { }
        }
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (_disposed || !_enabled) return;

        bool matched = _address != 0
            ? args.BluetoothAddress == _address
            : string.Equals(args.Advertisement.LocalName?.Trim(), DeviceName, StringComparison.OrdinalIgnoreCase);

        if (!matched) return;

        if (_address == 0)
        {
            _address = args.BluetoothAddress;
            _config.Bs1BluetoothAddress = _address;
            _config.Save();
        }

        if (!_connected && !_connecting && Environment.TickCount64 - _lastConnectAttemptTick >= 4000)
        {
            _ = TryConnectAsync();
        }
    }

    public async Task<bool> TryConnectAsync()
    {
        if (_disposed || !_enabled || _address == 0 || _connected)
            return _connected;

        if (!await _connLock.WaitAsync(0))
            return false;

        try
        {
            _lastConnectAttemptTick = Environment.TickCount64;
            _connecting = true;
            _statusText = $"正在连接 BS1 ({_address:X12})...";
            NotifyState();

            DropConnection(notify: false);

            var dev = await BluetoothLEDevice.FromBluetoothAddressAsync(_address);
            if (dev == null)
            {
                _statusText = "未发现 BS1（请确认通电且未连飞智空间站）";
                return false;
            }
            _dev = dev;

            var session = await GattSession.FromDeviceIdAsync(dev.BluetoothDeviceId);
            if (session != null)
            {
                session.MaintainConnection = true;
                _session = session;
            }

            var svcs = await dev.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached)
                .AsTask().WaitAsync(GattTimeout);
            if (svcs.Status != GattCommunicationStatus.Success || svcs.Services.Count == 0)
            {
                DropConnection(notify: false);
                _statusText = "BS1 GATT 服务未就绪（请先退出飞智空间站）";
                return false;
            }

            _service = svcs.Services[0];
            var chars = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached)
                .AsTask().WaitAsync(GattTimeout);
            var w = chars.Characteristics.FirstOrDefault(c => c.Uuid == WriteUuid);
            var n = chars.Characteristics.FirstOrDefault(c => c.Uuid == NotifyUuid);
            if (w == null || n == null)
            {
                DropConnection(notify: false);
                _statusText = "BS1 特征值不可用";
                return false;
            }

            _notifyChar = n;
            _notifyChar.ValueChanged += OnNotify;
            var cccd = await _notifyChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask().WaitAsync(GattTimeout);
            if (cccd != GattCommunicationStatus.Success)
            {
                DropConnection(notify: false);
                _statusText = "BS1 通知订阅失败";
                return false;
            }

            dev.ConnectionStatusChanged += OnConnectionStatusChanged;
            _writeChar = w;
            _connected = true;
            _silentCommands = 0;
            _lastSentSmartRpm = -1;
            _statusText = "已连接（BLE）";
            NotifyState();

            // Handshake & initial state query
            await SendAsync(Cmd.OpenDevice);
            await RefreshStatusAsync();
            return true;
        }
        catch (Exception ex)
        {
            DropConnection(notify: false);
            _statusText = $"连接失败：{ex.Message}";
            return false;
        }
        finally
        {
            _connecting = false;
            _connLock.Release();
            NotifyState();
        }
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender != _dev) return;
        bool up = sender.ConnectionStatus == BluetoothConnectionStatus.Connected;
        if (up == _connected) return;
        _connected = up;
        _statusText = up ? "已连接（BLE）" : "已断开（等待自动重连）";
        if (!up)
        {
            _currentRpm = 0;
            _targetRpm = 0;
            _lastSentSmartRpm = -1;
        }
        NotifyState();
    }

    private void OnNotify(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var f = args.CharacteristicValue.ToArray();
        if (f.Length < 5 || f[0] != 0x5A || f[1] != 0xA5) return;

        if (f[2] == Cmd.Pulse)
        {
            if (f.Length > 5) _autoStart = (f[5] & 2) != 0;
            if (f.Length > 10)
            {
                _currentRpm = f[7] | (f[8] << 8);
                _targetRpm = f[9] | (f[10] << 8);
            }
            NotifyState();
            return;
        }

        if (f[2] == _pendingCmd)
            _pending?.TrySetResult(f);
    }

    public async Task RefreshStatusAsync()
    {
        if (!_connected) return;
        var consult = await SendAsync(Cmd.Consult);
        if (consult is { Length: >= 4 })
        {
            _currentRpm = consult[0] | (consult[1] << 8);
            _targetRpm = consult[2] | (consult[3] << 8);
        }

        var dm = await SendAsync(Cmd.DeviceMode);
        if (dm is [var m, ..])
        {
            // Reply is mode+1 (0=stopped, 1..4=gears, 5=smart, 6=shutdown sentinel)
            _mode = m <= 5 ? m : -1;
        }

        var rgb = await SendAsync(Cmd.RgbIsOn);
        if (rgb is [var r, ..])
            _rgbOn = r == 1;

        NotifyState();
    }

    public async Task<(bool Ok, string Message)> SetManualGearAsync(int gear)
    {
        if (!_connected) return (false, "BS1 未连接");
        int g = Math.Clamp(gear, 0, 4);

        // Leave smart mode first so hardware accepts manual gear 0..4 cleanly
        if (_mode == 5)
            await SendAsync(Cmd.EndSmart);

        bool ok = await AckAsync(Cmd.ManualGear, (byte)g);
        if (ok)
        {
            _mode = g;
            _lastSentSmartRpm = -1;
            _config.Bs1Mode = g;
            _config.Save();
            NotifyState();
            return (true, g == 0 ? "BS1 已停止风扇" : $"BS1 已切换至 {g} 档");
        }
        return (false, "BS1 切换档位失败");
    }

    public async Task<(bool Ok, string Message)> EnableSmartModeAsync(int? initialRpm = null)
    {
        if (!_connected) return (false, "BS1 未连接");
        var reply = await SendAsync(Cmd.StartSmart);
        bool ok = reply is [1, ..] or [3, ..];
        if (ok)
        {
            _mode = 5;
            _config.Bs1Mode = 5;
            _config.Save();
            _lastSentSmartRpm = -1;
            if (initialRpm.HasValue)
                await SetSmartRpmAsync(initialRpm.Value);
            NotifyState();
            return (true, "BS1 已进入智能温控模式");
        }
        return (false, "BS1 进入智能模式失败");
    }

    public async Task<bool> SetSmartRpmAsync(int rpm)
    {
        if (!_connected) return false;
        int clamped = Math.Clamp(rpm, MinSmartRpm, MaxSmartRpm);
        if (_mode != 5)
        {
            var r = await SendAsync(Cmd.StartSmart);
            if (r is not ([1, ..] or [3, ..])) return false;
            _mode = 5;
        }
        if (Math.Abs(clamped - _lastSentSmartRpm) < 25)
            return true;

        bool ok = await AckAsync(Cmd.SetSpeed, (byte)(clamped & 0xFF), (byte)((clamped >> 8) & 0xFF));
        if (ok)
        {
            _lastSentSmartRpm = clamped;
            _targetRpm = clamped;
            NotifyState();
        }
        return ok;
    }

    public async Task<(bool Ok, string Message)> SetAutoStartAsync(bool enable)
    {
        if (!_connected) return (false, "BS1 未连接");
        // Protocol: 0x0C [1 = on, 2 = off]
        bool ok = await AckAsync(Cmd.AutoStart, (byte)(enable ? 1 : 2));
        if (ok)
        {
            _autoStart = enable;
            NotifyState();
            return (true, enable ? "BS1 通电自启已开启" : "BS1 通电自启已关闭");
        }
        return (false, "BS1 设置通电自启失败");
    }

    public async Task<(bool Ok, string Message)> SetRgbAsync(bool enable)
    {
        if (!_connected) return (false, "BS1 未连接");
        // Protocol: 0x46 [1 = on, 0 = off]
        bool ok = await AckAsync(Cmd.RgbOnOff, (byte)(enable ? 1 : 0));
        if (ok)
        {
            _rgbOn = enable;
            NotifyState();
            return (true, enable ? "BS1 灯效已开启" : "BS1 灯效已关闭");
        }
        return (false, "BS1 设置灯效失败");
    }

    /// <summary>
    /// Called every heartbeat tick (2s) with live GPU temperature &amp; Game Mode state.
    /// Automatically drives BS1 RPM when in Smart mode (Mode == 5).
    /// </summary>
    public void Tick(int gpuTempC, bool inGameMode)
    {
        if (_disposed || !_enabled) return;

        if (!_connected)
        {
            if (_address != 0 && !_connecting && Environment.TickCount64 - _lastConnectAttemptTick >= 15000)
                _ = TryConnectAsync();
            return;
        }

        if (_config.Bs1Mode == 5 && gpuTempC > 0)
        {
            int target = ComputeSmartRpm(gpuTempC, inGameMode);
            _ = SetSmartRpmAsync(target);
        }
    }

    public static int ComputeSmartRpm(int gpuTempC, bool inGameMode)
    {
        // Quiet & balanced GPU-driven curve (BS1 smart range: 1300~3000 RPM)
        int rpm = gpuTempC switch
        {
            < 48 => 1300,
            < 56 => 1500,
            < 64 => 1850,
            < 72 => 2250,
            < 78 => 2600,
            _    => 3000
        };
        if (inGameMode && rpm < 1850) rpm = 1850;
        return Math.Clamp(rpm, MinSmartRpm, MaxSmartRpm);
    }

    private async Task<bool> AckAsync(byte cmd, params byte[] payload) =>
        (await SendAsync(cmd, payload)) is [1, ..];

    private async Task<byte[]?> SendAsync(byte cmd, params byte[] payload)
    {
        await _ioLock.WaitAsync();
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (!_connected || _writeChar == null) return null;
                _pending = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingCmd = cmd;
                try
                {
                    var frame = BuildFrame(cmd, payload);
                    var st = await _writeChar.WriteValueAsync(frame.AsBuffer(), GattWriteOption.WriteWithoutResponse)
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                    if (st != GattCommunicationStatus.Success) continue;

                    var done = await Task.WhenAny(_pending.Task, Task.Delay(750));
                    if (done == _pending.Task)
                    {
                        var r = _pending.Task.Result;
                        int len = Math.Min(r[3] - 2, r.Length - 5);
                        _silentCommands = 0;
                        return r.AsSpan(4, Math.Max(len, 0)).ToArray();
                    }
                }
                catch { }
            }

            if (++_silentCommands >= 3 && _connected)
            {
                _silentCommands = 0;
                DropConnection();
                _statusText = "连接无响应，等待重连...";
                NotifyState();
            }
            return null;
        }
        finally
        {
            _pending = null;
            _ioLock.Release();
        }
    }

    private void DropConnection(bool notify = true)
    {
        bool was = _connected;
        _connected = false;
        _currentRpm = 0;
        _targetRpm = 0;
        _lastSentSmartRpm = -1;

        var n = _notifyChar;
        _notifyChar = null;
        if (n != null) { try { n.ValueChanged -= OnNotify; } catch { } }
        _writeChar = null;

        var s = _service;
        _service = null;
        try { s?.Dispose(); } catch { }

        var sess = _session;
        _session = null;
        try { sess?.Dispose(); } catch { }

        var d = _dev;
        _dev = null;
        if (d != null)
        {
            try { d.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
            try { d.Dispose(); } catch { }
        }

        if (was && notify) NotifyState();
    }

    private void NotifyState() => StateChanged?.Invoke(GetSnapshot());

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatcher();
        DropConnection(notify: false);
        try { _ioLock.Dispose(); } catch { }
        try { _connLock.Dispose(); } catch { }
    }
}
