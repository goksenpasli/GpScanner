using PdfViewer;
using System.Windows;
using System.Windows.Controls;

namespace GpScanner.ViewModel;

public class AllPdfViewerControl : DependencyObject
{
    public static readonly DependencyProperty AllPageNumberProperty = DependencyProperty.RegisterAttached("AllPageNumber", typeof(int), typeof(AllPdfViewerControl), new PropertyMetadata(1, AllPageNumberChanged));
    public static readonly DependencyProperty AllPageOrientationProperty = DependencyProperty.RegisterAttached(
        "AllPageOrientation",
        typeof(FitImageOrientation),
        typeof(AllPdfViewerControl),
        new PropertyMetadata(FitImageOrientation.Width, FitImageOrientationChanged));
    public static readonly DependencyProperty HideAllPdfControlsProperty = DependencyProperty.RegisterAttached("HideAllPdfControls", typeof(Visibility), typeof(AllPdfViewerControl), new PropertyMetadata(Visibility.Visible, HideAllPdfControlsChanged));

    public static int GetAllPageNumber(DependencyObject obj)
    {
        return (int)obj.GetValue(AllPageNumberProperty);
    }

    public static FitImageOrientation GetAllPageOrientation(DependencyObject obj)
    {
        return (FitImageOrientation)obj.GetValue(AllPageOrientationProperty);
    }

    public static Visibility GetHideAllPdfControls(DependencyObject obj)
    {
        return (Visibility)obj.GetValue(HideAllPdfControlsProperty);
    }

    public static void SetAllPageNumber(DependencyObject obj, int value)
    {
        obj.SetValue(AllPageNumberProperty, value);
    }

    public static void SetAllPageOrientation(DependencyObject obj, FitImageOrientation value)
    {
        obj.SetValue(AllPageOrientationProperty, value);
    }

    public static void SetHideAllPdfControls(DependencyObject obj, Visibility value)
    {
        obj.SetValue(HideAllPdfControlsProperty, value);
    }

    private static void AllPageNumberChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PdfViewer.PdfViewer pdfviewer)
        {
            pdfviewer.Sayfa = (int)e.NewValue;
        }
    }

    private static void FitImageOrientationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PdfViewer.PdfViewer pdfviewer)
        {
            pdfviewer.Orientation = (FitImageOrientation)e.NewValue;
        }
    }

    private static void HideAllPdfControlsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PdfViewer.PdfViewer pdfviewer)
        {
            pdfviewer.ToolBarVisibility = (Visibility)e.NewValue;
        }
        if (d is WrapPanel wrapPanel)
        {
            wrapPanel.Visibility = (Visibility)e.NewValue;
        }
    }
}