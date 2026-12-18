using UserControl = System.Windows.Controls.UserControl;

namespace UI.Controls
{
    /// <summary>
    /// Card displaying a single inventory reward and its claim state.
    /// </summary>
    public partial class InventoryRewardCard : UserControl
    {
        /// <summary>Initializes the inventory reward card.</summary>
        public InventoryRewardCard()
        {
            InitializeComponent();
        }

        private void RewardImage_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            var url = (sender as RoundedImage)?.SourceUrl;
            (System.Windows.Window.GetWindow(this) as MainWindow)?.ShowImagePreview(url);
            e.Handled = true;
        }
    }
}