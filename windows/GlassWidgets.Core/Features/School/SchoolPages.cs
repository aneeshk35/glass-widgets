using System.Text;

namespace GlassWidgets.Features.School;

/// <summary>Made-up pages and helpers the school checks share.</summary>
internal static class SchoolPages
{
    public static DateTime Date(int y, int m, int d, int h = 0, int min = 0) => SchoolDay.Start(new DateOnly(y, m, d)).AddHours(h).AddMinutes(min);
    /// <summary>A Wednesday, mid-morning.</summary>
    public static readonly DateTime Now = Date(2026, 9, 30, 10);
    public static readonly IReadOnlySet<string> None = new HashSet<string>();
    public static SchoolReply Page(string html, int status = 200, string path = "/x") => new SchoolReply.Page(status, path, Encoding.UTF8.GetBytes(html));
    public static readonly SchoolReply Elsewhere = new SchoolReply.Elsewhere(), Offline = new SchoolReply.Offline();

    /// <summary>Markup as the public scrapers and their saved pages show it; every name is made up.</summary>
    public const string Classwork = """
<!DOCTYPE html><html><head><title>HomeAccess</title><script>var x = "<div class='AssignmentClass'>no</div>";</script></head><body>
<form method="post" action="./Assignments.aspx" id="fmMain"><input type="hidden" name="__VIEWSTATE" value="V" />
<select name="ctl00$plnMain$ddlReportCardRuns" id="plnMain_ddlReportCardRuns"><option value="ALL">(All Runs)</option><option selected="selected" value="1-2027">1</option></select>
<div class="AssignmentClass">
  <div class="sg-header sg-header-square">
    <button id="plnMain_rptAssigmnetsByCourse_btnShowHide_0" type="button" class="sg-button"></button>
    <a class="sg-header-heading" href="#" onclick="OpenClassPopUpWithMarkingPeriod('4000520',1); return false;">
      0520 - 3    AP Biology
    </a>
    <span id="plnMain_rptAssigmnetsByCourse_lblLastUpdDate_0" class="sg-header-sub-heading">(Last Updated: 9/29/2026)</span>
    <span id="plnMain_rptAssigmnetsByCourse_lblHdrAverage_0" class="sg-header-heading sg-right" title="">Average 88.40</span>
  </div>
  <div class="sg-content-grid">
    <table class="sg-asp-table" cellspacing="0" rules="all" border="1" id="plnMain_rptAssigmnetsByCourse_dgCourseAssignments_0">
      <tr class="sg-asp-table-header-row"><td>Date Due</td><td>Date Assigned</td><td>Assignment</td><td>Category</td><td>Score</td><td>Total Points</td><td class="sg-view-quick">Weight</td><td class="sg-view-quick">Weighted Score</td><td class="sg-view-quick">Weighted Total Points</td><td class="sg-view-quick">Percentage</td></tr>
      <tr class="sg-asp-table-data-row"><td>10/01/2026</td><td>09/28/2026</td><td>
        <a title="Title: Assignment Course
Classwork: Reading &amp; Notes Ch. 7
Extra Credit: N" href="#" onclick="OpenAssignmentPopUp('4000520', '1', '6'); return false;">
          Reading &amp; Notes Ch. 7
        </a><label style="display:none">*</label></td><td>Daily</td><td>
        </td><td>10.00</td><td class="sg-view-quick">1.00</td><td class="sg-view-quick">&nbsp;</td><td class="sg-view-quick">10.0000</td><td class="sg-view-quick">&nbsp;</td></tr>
      <tr class="sg-asp-table-data-row"><td>09/22/2026</td><td>09/18/2026</td><td><a href="#">Osmosis Worksheet</a><label style="display:none">*</label></td><td>Daily</td><td>
          Z
        </td><td>20.00</td><td>1.00</td><td>0.00</td><td>20.0000</td><td>0.00%</td></tr>
      <tr class="sg-asp-table-data-row"><td>09/18/2026</td><td>09/16/2026</td><td><a href="#">Field Trip Form</a></td><td>Daily</td><td>X</td><td>10.00</td><td></td><td></td><td></td><td></td></tr>
      <tr class="sg-asp-table-data-row"><td>09/15/2026</td><td>&nbsp;</td><td><a href="#">Chapter 4 Quiz</a> <span>*</span></td><td>Minor</td><td>11.00</td><td>25.00</td><td></td><td></td><td></td><td>44.00%</td></tr>
    </table>
    <div class="sg-asp-table-group"><table class="sg-asp-table" id="plnMain_rptAssigmnetsByCourse_dgCourseCategories_0">
      <tr class="sg-asp-table-header-row"><td>Category</td><td>Student's Points</td><td>&nbsp;/ Maximum Points</td><td>&nbsp;= Percent</td></tr>
      <tr class="sg-asp-table-data-row"><td>Daily</td><td>0.0000</td><td>20.00</td><td>0.000%</td></tr></table></div>
  </div>
</div>
<div class="AssignmentClass">
  <div class="sg-header"><a class="sg-header-heading" href="#">1133H - 5    Algebra II Honors</a><span id="x_lblHdrAverage_1" class="sg-header-heading sg-right">Average 93.00%</span></div>
  <div class="sg-content-grid"><table class="sg-asp-table" id="x_dgCourseAssignments_1">
    <tr class="sg-asp-table-header-row"><th>Assignment</th><th>Score</th><th>Category</th><th>Date Due</th></tr>
    <tr class="sg-asp-table-data-row"><td><a href="#">Homework 6</a></td><td></td><td>Daily</td><td>10/2/2026</td></tr>
    <tr class="sg-asp-table-data-row"><td>Bell Ringer</td><td>I</td><td>Daily</td><td>9/29/2026</td></tr>
    <tr class="sg-asp-table-data-row"><td>Homework 5</td><td>Missing</td><td>Daily</td><td>9/28/2026</td></tr>
    <tr class="sg-asp-table-data-row"><td>Homework 4</td><td>9/10</td><td>Daily</td><td>9/25/2026</td></tr>
    <tr class="sg-asp-table-data-row"><td>Portfolio</td><td></td><td>Daily</td><td>&nbsp;</td></tr>
  </table></div>
</div>
<div class="AssignmentClass"><div class="sg-header"><a class="sg-header-heading" href="#">2201 - 1    Spanish III</a><span id="x_lblHdrAverage_2" class="sg-header-heading sg-right">Average</span></div><div class="sg-content-grid"></div></div>
<div class="AssignmentClass"><div class="sg-header"><a class="sg-header-heading" href="#">3301 - 2    Art I</a><span class="sg-header-sub-heading">This course was dropped as of 9/1/2026</span></div></div>
</form></body></html>
""";

    public const string LogOn = """
<html><head><title>Login</title></head><body><form action="/HomeAccess/Account/LogOn?ReturnUrl=%2fHomeAccess" method="post">
<input name="__RequestVerificationToken" type="hidden" value="t"><input name="LogOnDetails.UserName" type="text"><input name="LogOnDetails.Password" type="password"></form></body></html>
""";
}
