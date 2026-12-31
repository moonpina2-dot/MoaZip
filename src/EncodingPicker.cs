using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MoaZip.Core;
using static MoaZip.Display;

namespace MoaZip;

public partial class MainWindow
{
    private static void AddEncodings(ComboBox picker, bool preview)
    {
        void Add(int code, string text) => picker.Items.Add(new ComboBoxItem { Content = text, Tag = code });
        Add(0, preview ? "자동 감지" : "파일명 자동");
        Add(65001, "UTF-8");
        Add(949, "한국어 CP949");
        Add(932, "일본어 Shift-JIS");
        Add(936, "중국어 GBK");
        Add(950, "중국어 Big5");
        Add(437, "영어 CP437");
        Add(850, "서유럽 CP850");
        Add(1252, "서유럽 1252");
        Add(1251, "키릴 1251");
        Add(866, "키릴 CP866");
        Add(ArchiveText.RepairUtf8, "UTF-8 복원");
        Add(1361, "한국어 조합형");
        Add(1250, "중부유럽 1250");
        Add(1253, "그리스어 1253");
        Add(1254, "터키어 1254");
        Add(1255, "히브리어 1255");
        Add(1256, "아랍어 1256");
        Add(1257, "발트어 1257");
        Add(1258, "베트남어 1258");
        Add(874, "태국어 874");
        if (!preview) return;
        Add(1200, "UTF-16 LE");
        Add(1201, "UTF-16 BE");
        Add(12000, "UTF-32 LE");
        Add(12001, "UTF-32 BE");
    }

    private static void SelectCodePage(ComboBox picker, int codePage) =>
        picker.SelectedItem = picker.Items.Cast<ComboBoxItem>().Single(item => (int)item.Tag == codePage);

    private static FrameworkElement TextPreview(byte[] data)
    {
        var panel = new DockPanel();
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var picker = new ComboBox { Width = 160, Name = "TextEncoding" };
        AutomationProperties.SetName(picker, "본문 인코딩");
        AddEncodings(picker, true);
        var label = Note("");
        label.VerticalAlignment = VerticalAlignment.Center;
        label.Margin = new Thickness(12, 0, 0, 0);
        top.Children.Add(picker);
        top.Children.Add(label);
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        var text = new TextBox
        {
            Name = "PreviewText", IsReadOnly = true, FontFamily = new FontFamily("Consolas, Malgun Gothic, Segoe UI Emoji"),
            FontSize = 14, Height = double.NaN, VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0), Padding = new Thickness(12)
        };
        panel.Children.Add(text);
        picker.SelectionChanged += (_, _) =>
        {
            try
            {
                var choice = (int)((ComboBoxItem)picker.SelectedItem).Tag;
                var result = ArchiveText.Preview(data, choice);
                text.Text = result.Value;
                label.Text = choice == 0 ? $"감지한 인코딩   {result.Encoding}" : "원본 파일은 변경되지 않습니다.";
                label.Foreground = Resource<Brush>("Dull");
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                text.Clear();
                label.Text = "다른 인코딩을 선택해 주세요. 바이너리 파일은 표시할 수 없습니다.";
                label.Foreground = Resource<Brush>("Error");
            }
        };
        picker.SelectedIndex = 0;
        return panel;
    }
}
