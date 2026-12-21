using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace PizzaERP.Application.Tests;

public sealed class ApiNotificationsTests
{
    [Fact]
    public void AllCodesHaveDistinctNumbersAndMessages()
    {
        var codes = Enum.GetValues<NotificationCode>();
        Assert.Equal(codes.Length, codes.Select(code => (int)code).Distinct().Count());
        Assert.All(codes, code => Assert.False(string.IsNullOrWhiteSpace(ApiNotifications.Describe(code).Message)));
    }

    [Theory]
    [InlineData(50004, NotificationCode.InvalidCursor)]
    [InlineData(50100, NotificationCode.InvalidInput)]
    [InlineData(50112, NotificationCode.StaleVersion)]
    [InlineData(2601, NotificationCode.Conflict)]
    [InlineData(2627, NotificationCode.Conflict)]
    [InlineData(547, NotificationCode.Conflict)]
    [InlineData(-2, NotificationCode.DatabaseUnavailable)]
    public void MapsSqlErrorsToPublicCodes(int sqlNumber, NotificationCode expected)
        => Assert.Equal(expected, ApiNotifications.FromSqlNumber(sqlNumber));

    [Fact]
    public void ProblemUsesSameMessageAndCodeEverywhere()
    {
        var context = new DefaultHttpContext();
        var problem = ApiNotifications.Problem(NotificationCode.StaleVersion, context);
        var notification = Assert.IsType<ApiNotification>(problem.Extensions["notification"]);
        Assert.Equal(412, problem.Status);
        Assert.Equal(problem.Detail, notification.Message);
        Assert.Equal(notification.Code, problem.Extensions["errorCode"]);
        Assert.Equal("error", notification.Type);
        Assert.Equal(context.TraceIdentifier, problem.Extensions["traceId"]);
    }

    [Fact]
    public void DeleteReturnsBodyWithSuccessNotification()
    {
        var result = Assert.IsType<JsonHttpResult<ApiSuccess>>(ApiNotifications.Success(null, NotificationCode.Deleted));
        Assert.Equal(200, result.StatusCode);
        Assert.Null(result.Value!.Data);
        Assert.Equal(20003, result.Value.Notification.Code);
        Assert.Equal("success", result.Value.Notification.Type);
    }

    [Fact]
    public void CreatePreservesLocationAndNotification()
    {
        var result = Assert.IsType<Created<ApiSuccess>>(ApiNotifications.Success(new { id = 1 }, NotificationCode.Created, "/api/catalog/products/1"));
        Assert.Equal("/api/catalog/products/1", result.Location);
        Assert.Equal(201, result.StatusCode);
        Assert.Equal(20001, result.Value!.Notification.Code);
    }
}
