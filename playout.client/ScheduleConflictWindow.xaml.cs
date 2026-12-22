using System.Windows;

namespace OPOP.Client
{
    public enum ScheduleConflictChoice
    {
        LeaveGap,
        CutNow,
        SkipAhead
    }

    /// <summary>
    /// Prompts the operator to resolve a detected schedule conflict: an upcoming hard-scheduled
    /// item would arrive before the currently playing/queued item finishes.
    /// </summary>
    public partial class ScheduleConflictWindow : Window
    {
        public ScheduleConflictChoice Choice { get; private set; } = ScheduleConflictChoice.LeaveGap;

        public ScheduleConflictWindow(string currentItemTitle, string scheduledItemTitle, System.DateTime scheduledAt, System.TimeSpan overlap)
        {
            InitializeComponent();

            TxtMessage.Text =
                $"\"{scheduledItemTitle}\" is scheduled to play at {scheduledAt:HH:mm:ss}, but \"{currentItemTitle}\" " +
                $"is still expected to be playing at that time (overlap of about {overlap:mm\\:ss}).\n\n" +
                "Choose how to handle this conflict:";
        }

        private void BtnCut_Click(object sender, RoutedEventArgs e)
        {
            Choice = ScheduleConflictChoice.CutNow;
            DialogResult = true;
            Close();
        }

        private void BtnSkip_Click(object sender, RoutedEventArgs e)
        {
            Choice = ScheduleConflictChoice.SkipAhead;
            DialogResult = true;
            Close();
        }

        private void BtnLeaveGap_Click(object sender, RoutedEventArgs e)
        {
            Choice = ScheduleConflictChoice.LeaveGap;
            DialogResult = true;
            Close();
        }
    }
}
