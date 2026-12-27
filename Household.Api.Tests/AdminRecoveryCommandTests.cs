using Household.Api.Operations;

namespace Household.Api.Tests;

public class AdminRecoveryCommandTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("1", true)]
    [InlineData("ValidRecovery!2026", true)]
    public void Password_only_has_to_be_present(string? password, bool expected)
    {
        Assert.Equal(expected, AdminRecoveryCommand.PasswordMeetsRequirements(password));
    }
}
