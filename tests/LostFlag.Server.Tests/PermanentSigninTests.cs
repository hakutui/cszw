using LostFlag.Server.Application;
using Xunit;
namespace LostFlag.Server.Tests;
public sealed class PermanentSigninTests
{
    [Fact]
    public void HomeUsesNativeStringFieldsAndPrivateRewardTableId()
    {
        var home=PermanentSigninService.NativeReceipt(76005,5);
        Assert.Equal("1076005",(string?)home["login_bonus_id"]);Assert.Equal("5",(string?)home["step"]);
        Assert.Equal("0",(string?)home["enable_period"]);Assert.Equal(new[]{"1","2","3","4","5"},home["received_steps"]!.AsArray().Select(n=>(string?)n).ToArray());
    }
    [Fact]
    public void SameBusinessDayOrClockRewindCannotAdvanceButMissedDaysAreAllowed()
    {
        var d=new DateOnly(2026,11,25);
        Assert.True(PermanentSigninCatalog.IsDue(null,d));Assert.False(PermanentSigninCatalog.IsDue(d,d));
        Assert.False(PermanentSigninCatalog.IsDue(d,d.AddDays(-1)));Assert.True(PermanentSigninCatalog.IsDue(d,d.AddDays(4)));
    }
    [Fact]
    public void WrongManifestCannotChangePlayerRotation()
    {
        var f=Path.GetTempFileName();try{File.WriteAllText(f,"[]");Assert.Throws<InvalidDataException>(()=>PermanentSigninCatalog.Load(f));}finally{File.Delete(f);}
    }
}
