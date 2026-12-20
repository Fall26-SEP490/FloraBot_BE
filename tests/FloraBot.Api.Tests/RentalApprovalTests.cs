using System.Text.Json.Nodes;
using FloraBot.Api.Modules.KioskOps;
using Xunit;

namespace FloraBot.Api.Tests;

public class RentalApprovalTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(4, 2)]
    [InlineData(5, 2)]
    [InlineData(6, 3)]
    [InlineData(50, 25)]
    public void RentalLayoutIgnoresClientChoice(int capacity, int walk)
    {
        var request = new JsonObject { ["action"] = "request" };
        KioskApplications.SetInitialRentalLayout(request, capacity);
        Assert.Equal(walk, request["walk"]!.GetValue<int>());
        request["walk"] = capacity;
        KioskApplications.SetInitialRentalLayout(request, capacity);
        Assert.Equal(walk, request["walk"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("HN", "HN")]
    [InlineData(null, "HCM")]
    public void ApprovalUsesOnlyStoredDetails(string? region, string expected)
    {
        var id = Guid.NewGuid();
        var input = JsonNode.Parse("""
            {"unit":"K1","fee":250000,"name":"changed","address":"changed","lat":0,"lng":1,
             "region":"changed","phone":"changed","walk":5,"shop":"changed"}
            """)!.AsObject();
        var result = KioskApplications.ApprovalFromRequest(input, id, "Quận 1, Hồ Chí Minh, Việt Nam", 10.78, 106.69, region);
        Assert.Equal("Quận 1, Hồ Chí Minh, Việt Nam", result["address"]!.GetValue<string>());
        Assert.Equal(expected, result["region"]!.GetValue<string>());
        Assert.Equal(10.78, result["lat"]!.GetValue<double>());
        Assert.Equal(106.69, result["lng"]!.GetValue<double>());
        Assert.Equal("K1", result["unit"]!.GetValue<string>());
        Assert.Equal(250000, result["fee"]!.GetValue<int>());
        Assert.Equal(id.ToString(), result["id"]!.GetValue<string>());
        Assert.Equal(8, result.Count);
    }
    [Fact]
    public void ContractRequiresExplicitConsentAndCurrentOffer()
    {
        var input = JsonNode.Parse("""{"typeName":"Standard","slots":5,"fee":80000}""")!.AsObject();
        input["contractVersion"] = RentalContract.Version;
        bool Valid() => RentalContract.Matches(input, "Standard", 5, 80000);
        Assert.False(Valid());
        input["contractAccepted"] = "true";
        Assert.False(Valid());
        input["contractAccepted"] = false;
        Assert.False(Valid());
        input["contractAccepted"] = true;
        Assert.True(Valid());
        Assert.False(RentalContract.Matches(input, "Standard", 5, 90000));
        Assert.False(RentalContract.Matches(input, "Standard", 6, 80000));
        Assert.False(RentalContract.Matches(input, "Other", 5, 80000));
        input["contractVersion"] = "old";
        Assert.False(Valid());
    }
}
