using FloraBot.Api.Modules.Ai;
using Xunit;

namespace FloraBot.Api.Tests;

public class LocalAdvisorTests
{
    [Fact]
    public void CatalogHonorsIntentAndGroupsIdenticalProducts()
    {
        var input = FlowerChat.ApplyQuestionConstraints(new("Hoa sinh nhật 300k"), "Hoa sinh nhật 300k");
        Assert.Equal(300000L, input.Budget);
        FlowerChat.Candidate Make(string name) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), name, "", 220000, [],
            "PREORDER", null, null, 0, null, 0, null, null, null);
        var rose = Make("Hoa hồng sinh nhật");
        var response = FlowerChat.LocalAnswer(input.Question, false, [Make("Hoa ly"), rose, rose], input);
        Assert.Equal(2, response.Suggestions.Count);
        Assert.Equal(rose.Id, response.Suggestions[0].Id);
        Assert.Empty(FlowerChat.LocalAnswer(input.Question, true, [rose], input).Suggestions);
        Assert.Contains("tăng ngân sách", FlowerChat.LocalAnswer(input.Question, false, [], input).Message);
    }

    [Theory]
    [InlineData("Nên nhập tủ thế nào?", "vừa ô tủ")]
    [InlineData("Chuẩn bị hoa Tết", "mai vàng")]
    [InlineData("Gợi ý hoa 20/11", "tháng 11")]
    [InlineData("Viết mô tả", "kích thước")]
    [InlineData("Bán hoa tháng 3", "tháng 3")]
    public void SellerGuidanceWorksWithoutProvider(string question, string expected)
    {
        Assert.Contains(expected, FlowerChat.LocalAnswer(question, true, [], new(question)).Message);
    }
}
