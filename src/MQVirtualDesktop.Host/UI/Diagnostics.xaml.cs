using System.Globalization;
using System.Windows;

namespace MQVirtualDesktop;

sealed partial class Diagnostics : DeskWindow
{
    readonly string safeReport;

    public Diagnostics(Doctor doctor)
    {
        InitializeComponent();
        Result.Text = doctor.Advice;
        Report.Text = safeReport = doctor.Summary();
    }

    void Save(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "MQVirtualDesktop-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".json",
            DefaultExt = ".json", Filter = "JSON|*.json", OverwritePrompt = true
        };
        try
        {
            if (picker.ShowDialog(this) != true) return;
            File.WriteAllText(picker.FileName, safeReport);
            Notice.Text = L.Get("ReportSaved");
        }
        catch (Exception) { Notice.Text = L.Get("ReportFailed"); }
    }
    void Done(object sender, RoutedEventArgs e) => Close();
}
