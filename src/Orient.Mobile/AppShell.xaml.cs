using Orient.Mobile.Services;
using Orient.Mobile.Views;

namespace Orient.Mobile;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        Routing.RegisterRoute(Routes.Attendance, typeof(AttendancePage));
        Routing.RegisterRoute(Routes.Duty, typeof(DutyPage));
        Routing.RegisterRoute(Routes.Visits, typeof(VisitsPage));
        Routing.RegisterRoute(Routes.NewVisit, typeof(NewVisitPage));
        Routing.RegisterRoute(Routes.VisitDetail, typeof(VisitDetailPage));
        Routing.RegisterRoute(Routes.Fuel, typeof(FuelWizardPage));
        Routing.RegisterRoute(Routes.FuelHistory, typeof(FuelHistoryPage));
        Routing.RegisterRoute(Routes.MyAttendance, typeof(MyAttendancePage));
        Routing.RegisterRoute(Routes.MyRoute, typeof(MyRoutePage));
        Routing.RegisterRoute(Routes.Pending, typeof(PendingUploadsPage));
        Routing.RegisterRoute(Routes.Notifications, typeof(NotificationsPage));
        Routing.RegisterRoute(Routes.Settings, typeof(SettingsPage));
        // Enterprise modules (each page checks its permission when it opens)
        Routing.RegisterRoute(Routes.LeaveApply, typeof(LeaveApplyPage));
        Routing.RegisterRoute(Routes.MyLeave, typeof(MyLeavePage));
        Routing.RegisterRoute(Routes.LeaveApprovals, typeof(LeaveApprovalsPage));
        Routing.RegisterRoute(Routes.SalarySlips, typeof(SalarySlipVerifyPage));
        Routing.RegisterRoute(Routes.SalaryList, typeof(SalarySlipListPage));
        Routing.RegisterRoute(Routes.Inbox, typeof(InboxPage));
        Routing.RegisterRoute(Routes.BroadcastCreate, typeof(BroadcastCreatePage));
        Routing.RegisterRoute(Routes.BroadcastReports, typeof(BroadcastReportsPage));
        Routing.RegisterRoute(Routes.TeamTracking, typeof(TeamTrackingPage));
    }
}
