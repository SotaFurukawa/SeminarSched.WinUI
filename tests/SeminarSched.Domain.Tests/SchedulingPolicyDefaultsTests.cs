using SeminarSched.Domain.Scheduling;

namespace SeminarSched.Domain.Tests;

/// <summary>v1.18.0 ユーザー要望「コマ数の偏りを均等にする、出勤日をできるだけ減らす、生徒の授業日も
/// できるだけ減らす、1コマ当たりの生徒の対応人数（をできるだけ多くする）をデフォルトにしてほしい」の検証。</summary>
public sealed class SchedulingPolicyDefaultsTests
{
    [Fact]
    public void Default_EnablesTheFourRequestedPreferences_AndLeavesTheRestAsNone()
    {
        var policy = SchedulingPolicy.Default;

        Assert.Equal(TeacherLoadBalancePreference.Balance, policy.TeacherLoadBalancePreference);
        Assert.Equal(TeacherAttendanceDaysPreference.Concentrate, policy.TeacherAttendanceDaysPreference);
        Assert.Equal(StudentAttendanceDaysPreference.Concentrate, policy.StudentAttendanceDaysPreference);
        Assert.Equal(PairingSizePreference.Maximize, policy.PairingSizePreference);
        Assert.Equal(TeacherCountPerDayPreference.None, policy.TeacherCountPerDayPreference);
        Assert.Equal(TimeOfDayPreference.None, policy.TimeOfDayPreference);
        Assert.Equal(TeacherStudentConsecutivePreference.None, policy.TeacherStudentConsecutivePreference);
        Assert.Equal(2, policy.MaxStudentsPerTeacher);
    }

    [Fact]
    public void Default_ListsTheEnabledPreferencesFirst()
    {
        var enabled = new[]
        {
            SchedulingPolicyDimension.StudentAttendanceDays,
            SchedulingPolicyDimension.TeacherAttendanceDays,
            SchedulingPolicyDimension.PairingSize,
            SchedulingPolicyDimension.TeacherLoadBalance,
        };

        Assert.Equal(enabled, SchedulingPolicy.Default.PreferenceOrder.Take(4));
    }

    [Fact]
    public void CreateDefault_KeepsTheRequestedStudentsPerTeacher()
    {
        var policy = SchedulingPolicy.CreateDefault(3);

        Assert.Equal(3, policy.MaxStudentsPerTeacher);
        Assert.Equal(SchedulingPolicy.Default.PreferenceOrder, policy.PreferenceOrder);
        Assert.Equal(PairingSizePreference.Maximize, policy.PairingSizePreference);
    }

    [Fact]
    public void Neutral_ConsidersNothing()
    {
        var policy = SchedulingPolicy.Neutral;

        Assert.Equal(new SchedulingPolicy(), policy);
        Assert.Equal(TeacherLoadBalancePreference.None, policy.TeacherLoadBalancePreference);
        Assert.Equal(StudentAttendanceDaysPreference.None, policy.StudentAttendanceDaysPreference);
        Assert.NotEqual(SchedulingPolicy.Default, policy);
    }
}
