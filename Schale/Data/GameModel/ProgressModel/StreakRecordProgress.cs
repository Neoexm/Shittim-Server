namespace Schale.Data.GameModel;

public class StreakRecordProgress
{
    public DateTime LastLoginDay { get; set; }
    public int CurrentDay { get; set; }
    public int PeakDay { get; set; }
    public int ReceivedRewardDay { get; set; }
    public int RestoreDay { get; set; }
    public int AbsentDays { get; set; }
}
