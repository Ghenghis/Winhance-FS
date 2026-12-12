using System;
using System.Windows;
using System.Windows.Controls;

namespace Winhance.WPF.Features.FileManager.Views
{
    public partial class OrganizerView : UserControl
    {
        /// <summary>Height the preview always keeps for its header and a few groups.</summary>
        private const double PreviewRoom = 150;

        public OrganizerView()
        {
            InitializeComponent();
            // Plan C4: the setup panels (Downloads tidy, folder rules, compare and sync, source and destination) scroll
            // in what is left after the preview's room and the buttons, so nothing is cut off on a short window.
            SizeChanged += (_, _) => FitSetup();
            ActionBar.SizeChanged += (_, _) => FitSetup();
        }

        private void FitSetup()
        {
            var bar = ActionBar.ActualHeight + ActionBar.Margin.Top + ActionBar.Margin.Bottom;
            SetupScroll.MaxHeight = Math.Max(80, ActualHeight - bar - PreviewRoom);
        }
    }
}
