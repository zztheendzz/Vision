# Chế độ mở khuôn "2 bên A/B" và "1 khuôn" (đã bỏ khỏi code)

Ngày bỏ: 2026-12-23. Lý do: máy chạy tự động theo chế độ **khuôn chồng** (mỗi chồng chỉ mở khuôn trên HOẶC khuôn dưới),
hai chế độ này không dùng nữa. File này giữ nguyên đoạn code đã bỏ để lắp lại khi cần.
Code dưới đây khớp với bản trước commit bỏ chế độ (xem thêm lịch sử git của các file liên quan).

## Hai chế độ làm gì

| Chế độ | Luật mở khuôn (chạy tự động) |
|---|---|
| **2 bên A/B: mỗi bên chỉ 1 khuôn mở** | Mỗi khuôn có ô "Bên" (A / B). Trong cùng một bên, chỉ 1 khuôn được mở; có khuôn cùng bên đang mở hoặc chưa rõ mở / đóng thì không mở khuôn khác. OPEN ALL không dùng được. |
| **Toàn hệ thống chỉ 1 khuôn mở** | Cả hệ thống chỉ 1 khuôn được mở (khuôn khác đang mở hoặc chưa rõ thì không mở). Thêm: khuôn ngay trên (ô "Dưới" = số khuôn này) có bất kỳ bất thường nào, hoặc đang TẮT trong cấu hình, thì khuôn dưới không được mở. OPEN ALL không dùng được. |
| Chung cho hai chế độ | Khuôn kề trên / kề dưới vừa báo lỗi khi mở (OpenFaulted) thì khuôn này không được mở (cả hai chiều). |

## Cách lắp lại

1. **`Communication/Common/Config/DeviceSchemas.cs`**
   - Thêm lại 3 hằng chế độ (trong class `DeviceSchemas`):
```csharp
public const string OpenModeStacked = "Khuôn chồng: mở trên HOẶC dưới";
public const string OpenModeSides = "2 bên A/B: mỗi bên chỉ 1 khuôn mở";
public const string OpenModeSingle = "Toàn hệ thống chỉ 1 khuôn mở";
```

   - Thêm lại ô chọn chế độ vào nhóm ô chung của Khuôn (cạnh các ô `Hs.*`):
```csharp
Choice("OpenMode", "Chế độ đóng/mở khuôn", OpenModeStacked,
       new[] { OpenModeStacked, OpenModeSides, OpenModeSingle }, "Chế độ đóng/mở"),
```

   - Thêm lại ô "Bên" vào ô riêng từng khuôn (cạnh ô `BelowNo`), và **bỏ** `"Side"` khỏi `RemovedAddressKeys[DeviceType.Fixture]`:
```csharp
Choice("Side", "Bên (A / B)", "A", new[] { "A", "B" }, "Kết nối"),
```

2. **`Machine/Fixture/FixtureUnit.cs`** – thêm lại 2 thuộc tính (cạnh `BelowNo`):
```csharp
/// <summary>Bên A hoặc B của khuôn này (chế độ 2 bên).</summary>
// Bên của khuôn (A / B) cho chế độ 2 bên
public string Side => Config.GetString("Side").Trim().ToUpperInvariant() == "B" ? "B" : "A";
```

```csharp
/// <summary>Chế độ đóng/mở đang chọn (1 trong 3, chung cho mọi khuôn).</summary>
public string OpenMode
{
    get
    {
        // Chế độ mở (ô chung): khuôn chồng / 2 bên / 1 khuôn; giá trị lạ thì coi là khuôn chồng
        string m = _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "OpenMode");
        return m == DeviceSchemas.OpenModeSides || m == DeviceSchemas.OpenModeSingle ? m : DeviceSchemas.OpenModeStacked;
    }
}
```

   và trong `CheckInterlockAsync`, nhánh `case FixtureCommand.OpenAll:`, thêm lại ở đầu:
```csharp
// OPEN ALL chỉ dùng ở chế độ khuôn chồng
if (OpenMode != DeviceSchemas.OpenModeStacked)
    return "OPEN ALL không dùng được ở chế độ này (mỗi bên / toàn hệ thống chỉ mở 1 khuôn)";
```

3. **`Machine/Fixture/FixtureInterlock.cs`** – trong `OpenBlockReason`, ngay sau đoạn kiểm slot BUSY, thêm lại
   (cần `using Communication.Common.Config;` ở đầu file). Phần khuôn chồng đặt sau đoạn này giữ nguyên:
```csharp
// Khuôn kề trên / kề dưới đang lỗi mở: không mở khuôn này.
// Chế độ khuôn chồng KHÔNG dùng luật này (khuôn dưới lỗi vẫn mở được khuôn trên): xét riêng ở cuối hàm
// Xét mọi khuôn khác: khuôn KỀ TRÊN hoặc KỀ DƯỚI đang lỗi khi mở thì khuôn này không được mở
if (u.OpenMode != DeviceSchemas.OpenModeStacked)
foreach (var d in all)
{
    // Bỏ qua chính nó và khuôn không lỗi mở
    if (d == u || !d.OpenFaulted) continue;
    // Kề nhau: khuôn này nằm trên d (BelowNo của u = d), hoặc d nằm trên khuôn này (BelowNo của d = u)
    bool neighbour = (u.BelowNo > 0 && d.FixtureNo == u.BelowNo) || (d.BelowNo > 0 && d.BelowNo == u.FixtureNo);
    if (neighbour) return $"{u.Name}: {d.Name} (khuôn {d.FixtureNo:00}) báo lỗi khi mở, khuôn kề trên / dưới không được mở";
}

// Chế độ mở của khuôn (cấu hình): khuôn chồng / 2 bên A-B / 1 khuôn
string mode = u.OpenMode;

// CHẾ ĐỘ 1 KHUÔN: khuôn ngay trên có bất thường → khuôn này (khuôn dưới) không được mở
if (mode == DeviceSchemas.OpenModeSingle)
{
    // Khuôn trên = khuôn có ô 'Dưới' trỏ tới khuôn này
    foreach (var up in all.Where(d => d != u && d.BelowNo > 0 && d.BelowNo == u.FixtureNo))
    {
        // Khuôn trên có bất thường gì không (mất kết nối, lỗi, chưa rõ trạng thái, slot lỗi, cần kiểm, ...)
        string? why = up.Abnormality();
        // Có bất thường → khuôn dưới (khuôn này) không được mở
        if (why != null)
            return $"{u.Name}: khuôn trên ({up.Name}, khuôn {up.FixtureNo:00}) {why}, khuôn dưới không được mở";
    }
    // Khuôn trên đang TẮT trong cấu hình (app không theo dõi được) → cũng không cho mở khuôn dưới
    foreach (var (name, no) in u.DisabledUppers())
        return $"{u.Name}: khuôn trên ({name}, khuôn {no:00}) đang TẮT trong cấu hình, không biết tình trạng nên khuôn dưới không được mở. " +
               "Không dùng khuôn đó nữa thì xóa ô 'Dưới' của nó";
}

// CHẾ ĐỘ 2 BÊN hoặc 1 KHUÔN: mỗi phạm vi chỉ được mở 1 khuôn
if (mode != DeviceSchemas.OpenModeStacked)
{
    // Chế độ 2 bên / 1 khuôn: trong phạm vi (cùng bên, hoặc cả hệ thống) chỉ 1 khuôn được mở
    // Xét mọi khuôn khác
    foreach (var d in all)
    {
        if (d == u) continue;
        // Chế độ 2 bên: chỉ xét khuôn cùng bên (A với A, B với B)
        if (mode == DeviceSchemas.OpenModeSides && d.Side != u.Side) continue;
        // Tên phạm vi để ghi vào câu báo lỗi
        string scope = mode == DeviceSchemas.OpenModeSides ? $"bên {u.Side}" : "hệ thống";
        // Có khuôn khác trong phạm vi đang mở → không mở thêm
        if (d.IsOpen == true) return $"{u.Name}: {d.Name} (khuôn {d.FixtureNo:00}) đang mở, mỗi {scope} chỉ được mở 1 khuôn";
        // Có khuôn chưa rõ mở / đóng → không mở (an toàn)
        if (d.IsOpen == null) return $"{u.Name}: chưa biết {d.Name} (khuôn {d.FixtureNo:00}) đang mở hay đóng, kiểm trạng thái trước";
    }
    // Không vướng gì → được mở
    return null;
}
```

4. **`UI/Devices/Fixture/FixtureConfigView.xaml`** – thêm lại cột "Bên" vào bảng khuôn (trước cột "Dưới"):
```xml
<DataGridTemplateColumn Header="Bên" Width="56">
    <DataGridTemplateColumn.CellTemplate>
        <DataTemplate>
            <ComboBox Margin="0,1" SelectedValuePath="Content"
                      SelectedValue="{Binding FieldMap[Side].Text, Mode=TwoWay}"
                      ToolTip="Khuôn nằm bên A hay bên B (dùng ở chế độ 2 bên A/B: mỗi bên chỉ 1 khuôn mở).">
                <ComboBoxItem Content="A" />
                <ComboBoxItem Content="B" />
            </ComboBox>
        </DataTemplate>
    </DataGridTemplateColumn.CellTemplate>
</DataGridTemplateColumn>
```

