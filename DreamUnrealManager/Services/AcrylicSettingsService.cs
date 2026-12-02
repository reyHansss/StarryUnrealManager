using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;

namespace DreamUnrealManager.Services
{
    public sealed class AcrylicSettingsService : INotifyPropertyChanged
    {
        public static AcrylicSettingsService Instance { get; } = new();

        private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

        private AcrylicSettingsService()
        {
            _saveTimer.Tick += (_, _) => Save();
            _tintOpacity = Clamp(SettingsService.Get("App.Theme.Acrylic.TintOpacity", 0.6));
            _tintLuminosityOpacity = Clamp(SettingsService.Get("App.Theme.Acrylic.TintLuminosityOpacity", 0.0));
        }

        private double _tintOpacity;
        public double TintOpacity
        {
            get => _tintOpacity;
            set
            {
                var v = Clamp(value);
                if (_tintOpacity != v)
                {
                    _tintOpacity = v;
                    ScheduleSave();
                    OnPropertyChanged();
                }
            }
        }

        private double _tintLuminosityOpacity;
        public double TintLuminosityOpacity
        {
            get => _tintLuminosityOpacity;
            set
            {
                var v = Clamp(value);
                if (_tintLuminosityOpacity != v)
                {
                    _tintLuminosityOpacity = v;
                    ScheduleSave();
                    OnPropertyChanged();
                }
            }
        }

        private void ScheduleSave()
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        internal void Save()
        {
            if (!_saveTimer.IsEnabled)
                return;

            _saveTimer.Stop();
            try
            {
                SettingsService.Set("App.Theme.Acrylic.TintOpacity", _tintOpacity);
                SettingsService.Set("App.Theme.Acrylic.TintLuminosityOpacity", _tintLuminosityOpacity);
            }
            catch (Exception ex)
            {
                AppLogService.Error("保存亚克力设置失败", ex, "Settings");
            }
        }

        private static double Clamp(double v) => Math.Clamp(v, 0, 1);

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
