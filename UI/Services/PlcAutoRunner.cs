using Communication.Configuration;
using Communication.Drivers;
using HalconDotNet;
using Microsoft.VisualBasic;
using System;
using System.Collections.Generic;
using System.Text;
using Vision.Runtime;

namespace UI.Services
{
    /// <summary>
    /// Chạy tự động theo tín hiệu PLC (bắt tay bằng bit):
    ///   1. PLC bật "Bit PLC yêu cầu chụp" = 1 (mặc định M601). Chương trình đọc liên tục; thấy 1 thì HẠ NGAY bit này về 0 (đã nhận lệnh),
    ///      rồi xóa các bit kết quả cũ, chụp, chạy đồ thị, gửi độ bù cho robot (chế độ Chạy thật), lưu kết quả.
    ///   2. Chương trình ghi kết quả về PLC: Bit OK / Bit NG / Bit lỗi (một trong ba), rồi CUỐI CÙNG mới đặt "Bit vision xong" = 1.
    ///   3. PLC thấy Bit xong = 1 thì đọc kết quả. Các bit kết quả được xóa ở lần yêu cầu chụp kế tiếp (hoặc khi dừng chạy tự động).
    /// PLC chỉ cần bật bit yêu cầu một lần và chờ Bit xong; không cần tự hạ bit yêu cầu. Bit nào để trống thì bỏ qua, nhưng phải có ít nhất một bit báo về.
    /// Chỉ dùng PLC đầu tiên đang kết nối. Vòng đọc chạy ở thread nền; hàm runCycle phải tự chuyển về UI thread nếu cần.
    /// </summary>
    /// <summary>Kết quả một lượt: kết luận check lệch + trạng thái đọc mã QR (báo PLC bằng bit riêng).</summary>
    public readonly record struct CycleOutcome(RunVerdict Verdict, QrState Qr);

    /// <summary>Cách bắt đầu một lượt chạy tự động.</summary>
    public enum AutoTriggerMode
    {
        /// <summary>Chờ PLC bật bit yêu cầu chụp, rồi mới chụp.</summary>
        PlcBit,
        /// <summary>Camera chạy Hardware trigger: có ảnh về là chạy một lượt. PLC không đẩy bit yêu cầu.</summary>
        Hardware
    }

    public sealed class PlcAutoRunner : IDisposable
    {
        private const int MaxReadFailures = 5;

        private sealed record Bits(string Done, string Ok, string Ng, string Err, string QrOk, string QrFail);

        private readonly DeviceManager _devices;
        private readonly Func<int, CancellationToken, Task<CycleOutcome>> _runCycle;
        private readonly Action<string> _log;
        private CancellationTokenSource? _cts;

        /// <summary>Báo khi vòng tự dừng vì lỗi (mất liên lạc PLC, không ghi được kết quả...). Không báo khi người dùng tự dừng.</summary>
        public event Action<string>? Stopped;

        public bool IsRunning { get; private set; }

        /// <summary>Chế độ bắt đầu lượt. Đặt trước khi gọi Start.</summary>
        public AutoTriggerMode TriggerMode { get; set; } = AutoTriggerMode.PlcBit;

        /// <summary>Chế độ Hardware: chạy một lượt với ảnh đã chụp (khóa = tên camera). Bên nhận sở hữu và giải phóng ảnh.</summary>
        public Func<int, Dictionary<string, HImage>, CancellationToken, Task<CycleOutcome>>? RunFrameCycle { get; set; }

        public PlcAutoRunner(DeviceManager devices, Func<int, CancellationToken, Task<CycleOutcome>> runCycle, Action<string> log)
        {
            _devices = devices;
            _runCycle = runCycle;
            _log = log;
        }

        /// <summary>Bắt đầu. Trả về lỗi (chữ) nếu chưa đủ điều kiện; null nếu đã chạy.</summary>
        public string? Start()
        {
            if (IsRunning) return null;

            var plcs = _devices.ConnectedPlcs();
            if (plcs.Count == 0) return "Chưa có PLC nào kết nối.";

            var (cfg, plc) = plcs[0];
            string trigger = cfg.GetString("CameraTrigger").Trim();
            bool hardware = TriggerMode == AutoTriggerMode.Hardware;
            if (hardware && RunFrameCycle == null) return "Chưa gắn hàm chạy theo ảnh cho chế độ Hardware.";
            if (!hardware && trigger.Length == 0) return $"Chưa đặt 'Bit PLC yêu cầu chụp' cho {cfg.Name}.";

            var bits = new Bits(cfg.GetString("DoneBit").Trim(), cfg.GetString("OkBit").Trim(),
                                cfg.GetString("NgBit").Trim(), cfg.GetString("VisionErrBit").Trim(),
                                cfg.GetString("QrOkBit").Trim(), cfg.GetString("QrFailBit").Trim());
            if (bits.Done.Length + bits.Ok.Length + bits.Ng.Length + bits.Err.Length == 0)
                return $"Chưa đặt bit nào để báo kết quả về PLC cho {cfg.Name} (Bit vision xong / OK / NG / lỗi).";

            string fovReg = cfg.GetString("FovReg").Trim();      // trống = không dùng FOV
            int pollMs = Math.Clamp(cfg.GetInt("PollMs", 20), 10, 1000);

            _cts = new CancellationTokenSource();
            IsRunning = true;
            var ct = _cts.Token;
            if (hardware)
            {
                var cams = _devices.ConnectedCameras();
                _ = Task.Run(() => HardwareLoopAsync(plc, cfg.Name, cams, fovReg, bits, ct));
                _log($"[tự động] Bật chế độ Hardware: chờ camera tự trigger" + (fovReg.Length > 0 ? $"; số FOV đọc từ {fovReg} khi có ảnh." : "."));
                return null;
            }
            _ = Task.Run(() => LoopAsync(plc, cfg.Name, trigger, fovReg, bits, pollMs, ct));
            _log($"[tự động] Bật. Chờ bit {trigger} của {cfg.Name} lên 1" + (fovReg.Length > 0 ? $"; số FOV đọc từ {fovReg}." : "."));
            return null;
        }

        public void Stop() => _cts?.Cancel();

        private async Task LoopAsync(IPlcDriver plc, string plcName, string trigger, string fovReg, Bits bits, int pollMs, CancellationToken ct)
        {
            string? stopReason = null;
            try
            {
                await ClearAsync(plc, bits, ct);
                int failures = 0;

                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(pollMs, ct);

                    bool now;
                    try
                    {
                        now = await plc.ReadBitAsync(trigger, ct);
                        failures = 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (++failures >= MaxReadFailures)
                        {
                            stopReason = $"Mất liên lạc với {plcName}: {ex.Message}";
                            break;
                        }
                        continue;
                    }

                    if (!now) continue;

                    // Số FOV phải đọc trước khi PLC có thể đổi nó: PLC ghi FOV rồi mới bật bit chụp
                    int fov = -1;
                    string? fovError = null;
                    if (fovReg.Length > 0)
                    {
                        try { fov = await plc.ReadWordAsync(fovReg, ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { fovError = $"Không đọc được thanh ghi FOV {fovReg}: {ex.Message}"; }
                    }

                    // Nhận lệnh: hạ bit yêu cầu về 0 ngay để PLC biết đã nhận, rồi xóa kết quả cũ
                    try
                    {
                        await plc.WriteBitAsync(trigger, false, ct);
                        await ClearAsync(plc, bits, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        stopReason = $"Không hạ được bit yêu cầu chụp {trigger} của {plcName}: {ex.Message}";
                        break;
                    }

                    _log($"[tự động] {plcName} yêu cầu chụp ({trigger}=1, đã hạ về 0)" + (fovReg.Length > 0 ? $", FOV {fov}" : ""));
                    CycleOutcome outcome;
                    if (fovError != null)
                    {
                        _log($"[tự động - LỖI] {fovError}");
                        outcome = new CycleOutcome(RunVerdict.Error, QrState.None);
                    }
                    else
                    {
                        try { outcome = await _runCycle(fov, ct); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            _log($"[tự động - LỖI] {ex.Message}");
                            outcome = new CycleOutcome(RunVerdict.Error, QrState.None);
                        }
                    }

                    try { await WriteResultAsync(plc, bits, outcome, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        stopReason = $"Không ghi được kết quả về {plcName}: {ex.Message}";
                        break;
                    }
                    _log($"[tự động] Đã báo {plcName}: {outcome.Verdict}" + (outcome.Qr == QrState.None ? "" : outcome.Qr == QrState.Read ? ", QR đọc được" : ", QR KHÔNG đọc được"));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { stopReason = ex.Message; }
            finally
            {
                // Dừng thì hạ các bit báo về PLC, để PLC không đọc nhầm kết quả cũ
                try { await ClearAsync(plc, bits, CancellationToken.None); } catch { }
                IsRunning = false;
                _cts?.Dispose();
                _cts = null;
                if (stopReason != null) Stopped?.Invoke(stopReason);
            }
        }

        // Chế độ Hardware: camera tự trigger, có khung về là chạy một lượt. Khung đến lúc đang bận bị bỏ (ghi log).
        private async Task HardwareLoopAsync(IPlcDriver plc, string plcName,
            IReadOnlyList<(DeviceConfig Config, Communication.Camera.HalconCamera Camera)> cams, string fovReg, Bits bits, CancellationToken ct)
        {
            string? stopReason = null;
            try
            {
                await ClearAsync(plc, bits, ct);
                if (cams.Count == 0) { stopReason = "Không có camera nào đang kết nối."; return; }

                // Mỗi camera một vòng chờ riêng; lượt chạy tuần tự (busy) vì cùng đồ thị
                var gate = new SemaphoreSlim(1, 1);
                using var stopAll = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var tasks = cams.Select(c => Task.Run(async () =>
                {
                    while (!stopAll.IsCancellationRequested)
                    {
                        HImage img;
                        try { img = await c.Camera.WaitNextFrameAsync(stopAll.Token); }
                        catch (OperationCanceledException) { return; }
                        catch (Exception ex)
                        {
                            stopReason ??= $"Camera {c.Config.Name} lỗi khi chờ ảnh: {ex.Message}";
                            stopAll.Cancel();
                            return;
                        }

                        if (!gate.Wait(0))
                        {
                            img.Dispose();
                            _log($"[tự động] Bỏ ảnh của {c.Config.Name}: đang xử lý lượt trước.");
                            continue;
                        }
                        try
                        {
                            int fov = -1;
                            string? fovError = null;
                            if (fovReg.Length > 0)
                            {
                                try { fov = await plc.ReadWordAsync(fovReg, stopAll.Token); }
                                catch (Exception ex) when (ex is not OperationCanceledException) { fovError = $"Không đọc được thanh ghi FOV {fovReg}: {ex.Message}"; }
                            }
                            try { await ClearAsync(plc, bits, stopAll.Token); }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                img.Dispose();
                                stopReason ??= $"Không xóa được bit kết quả của {plcName}: {ex.Message}";
                                stopAll.Cancel();
                                return;
                            }

                            _log($"[tự động] {c.Config.Name} có ảnh (hardware trigger)" + (fovReg.Length > 0 ? $", FOV {fov}" : ""));
                            CycleOutcome outcome;
                            if (fovError != null)
                            {
                                img.Dispose();
                                _log($"[tự động - LỖI] {fovError}");
                                outcome = new CycleOutcome(RunVerdict.Error, QrState.None);
                            }
                            else
                            {
                                var frames = new Dictionary<string, HImage> { [c.Config.Name] = img };
                                try { outcome = await RunFrameCycle!(fov, frames, stopAll.Token); }
                                catch (OperationCanceledException) { return; }
                                catch (Exception ex)
                                {
                                    _log($"[tự động - LỖI] {ex.Message}");
                                    outcome = new CycleOutcome(RunVerdict.Error, QrState.None);
                                }
                            }

                            try { await WriteResultAsync(plc, bits, outcome, stopAll.Token); }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                stopReason ??= $"Không ghi được kết quả về {plcName}: {ex.Message}";
                                stopAll.Cancel();
                                return;
                            }
                            _log($"[tự động] Đã báo {plcName}: {outcome.Verdict}" + (outcome.Qr == QrState.None ? "" : outcome.Qr == QrState.Read ? ", QR đọc được" : ", QR KHÔNG đọc được"));
                        }
                        finally { gate.Release(); }
                    }
                })).ToArray();
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { stopReason = ex.Message; }
            finally
            {
                try { await ClearAsync(plc, bits, CancellationToken.None); } catch { }
                IsRunning = false;
                _cts?.Dispose();
                _cts = null;
                if (stopReason != null) Stopped?.Invoke(stopReason);
            }
        }

        // Kết quả trước, "xong" sau cùng: PLC thấy xong = 1 thì kết quả đã sẵn sàng
        private static async Task WriteResultAsync(IPlcDriver plc, Bits bits, CycleOutcome outcome, CancellationToken ct)
        {
            var verdict = outcome.Verdict;
            await WriteAsync(plc, bits.Ok, verdict == RunVerdict.Ok, ct);
            await WriteAsync(plc, bits.Ng, verdict == RunVerdict.Ng, ct);
            await WriteAsync(plc, bits.Err, verdict == RunVerdict.Error, ct);
            // QR: không có ReadCode nào chạy (None) thì cả hai bit = 0
            await WriteAsync(plc, bits.QrOk, outcome.Qr == QrState.Read, ct);
            await WriteAsync(plc, bits.QrFail, outcome.Qr == QrState.Failed, ct);
            await WriteAsync(plc, bits.Done, true, ct);
        }

        // Xóa "xong" trước, rồi mới xóa kết quả
        private static async Task ClearAsync(IPlcDriver plc, Bits bits, CancellationToken ct)
        {
            await WriteAsync(plc, bits.Done, false, ct);
            await WriteAsync(plc, bits.Ok, false, ct);
            await WriteAsync(plc, bits.Ng, false, ct);
            await WriteAsync(plc, bits.Err, false, ct);
            await WriteAsync(plc, bits.QrOk, false, ct);
            await WriteAsync(plc, bits.QrFail, false, ct);
        }

        private static Task WriteAsync(IPlcDriver plc, string address, bool value, CancellationToken ct)
            => address.Length == 0 ? Task.CompletedTask : plc.WriteBitAsync(address, value, ct);

        public void Dispose() => Stop();
    }
}
