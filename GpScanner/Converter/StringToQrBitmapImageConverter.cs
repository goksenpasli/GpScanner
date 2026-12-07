using Extensions;
using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace GpScanner.Converter;

public sealed class StringToQrBitmapImageConverter : IValueConverter
{
    private readonly QrCode.QrCode qrcode = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is string data && !string.IsNullOrWhiteSpace(data) ? qrcode.GenerateQr(data, 200, 200) : null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is WriteableBitmap bitmapImage ? qrcode.GetImageBarcodeResult(BitmapFrame.Create(bitmapImage.ToBitmapImage())) : null;
    }
}