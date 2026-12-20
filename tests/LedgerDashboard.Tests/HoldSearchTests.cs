using LedgerDashboard.Services;

namespace LedgerDashboard.Tests;

public class HoldSearchTests
{
    [Fact]
    public void NextPagePreservesFiltersAndEscapesCursor()
    {
        var path = HoldSearch.ListPath(25, " account-id ", "transfer-id", "ACTIVE");
        Assert.Equal("api/v1/holds?limit=25&account_id=account-id&transfer_id=transfer-id&status=ACTIVE&cursor=a%2Bb%2F%3D", HoldSearch.NextPage(path, "a+b/="));
    }

    [Fact]
    public void EmptyFiltersAreOmitted()
    {
        Assert.Equal("api/v1/holds?limit=20", HoldSearch.ListPath(20, "", " ", ""));
    }
}
