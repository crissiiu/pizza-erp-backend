using Microsoft.AspNetCore.Mvc;

public enum NotificationCode
{
    Loaded = 20000, Created = 20001, Updated = 20002, Deleted = 20003,
    InvalidInput = 40000, InvalidCategory = 40001, InvalidCategoryFilter = 40002,
    InvalidPage = 50001, InvalidPageSize = 50002, InvalidLimit = 50003, InvalidCursor = 50004,
    Unauthorized = 40100, Forbidden = 40300, NotFound = 50104, Conflict = 50109,
    StaleVersion = 50112, PreconditionRequired = 42800, BusinessRule = 42200,
    InternalError = 50000, DatabaseUnavailable = 50300,
    RateLimited = 42900,
    DuplicateCategoryCode = 50201, DuplicateCategoryName = 50202,
    CategoryHasProducts = 50203, CategoryHasChildren = 50204,
    InvalidCategoryParent = 50205, CategoryCycle = 50206, CategoryDepthExceeded = 50207
}

public sealed record ApiNotification(int Code, string Message, string Type);
public sealed record ApiSuccess(object? Data, ApiNotification Notification);

public static class ApiNotifications
{
    public static (int Status, string Message) Describe(NotificationCode code) => code switch
    {
        NotificationCode.RateLimited => (429, "Too many requests. Retry later."),
        NotificationCode.DuplicateCategoryCode => (409, "Mã danh mục đã tồn tại."),
        NotificationCode.DuplicateCategoryName => (409, "Tên danh mục đã tồn tại."),
        NotificationCode.CategoryHasProducts => (409, "Không thể xóa danh mục còn sản phẩm, kể cả sản phẩm đã xóa mềm."),
        NotificationCode.CategoryHasChildren => (409, "Không thể xóa danh mục còn danh mục con."),
        NotificationCode.InvalidCategoryParent => (409, "Danh mục cha không tồn tại, đã xóa hoặc ngừng hoạt động."),
        NotificationCode.CategoryCycle => (409, "Không thể chuyển danh mục vào chính nó hoặc danh mục con của nó."),
        NotificationCode.CategoryDepthExceeded => (409, "Cây danh mục không được vượt quá 20 cấp."),
        NotificationCode.Loaded => (200, "Lấy dữ liệu thành công."),
        NotificationCode.Created => (201, "Thêm mới thành công."),
        NotificationCode.Updated => (200, "Cập nhật thành công."),
        NotificationCode.Deleted => (200, "Xóa thành công."),
        NotificationCode.InvalidCategory => (400, "Danh mục không hợp lệ. Chỉ nhận PIZZA, SIDE, DRINK hoặc ALL."),
        NotificationCode.InvalidCategoryFilter => (400, "Bộ lọc danh mục không hợp lệ. Chỉ dùng category hoặc categoryId; lọc danh mục con cần categoryId."),
        NotificationCode.InvalidPage => (400, "Số trang không hợp lệ hoặc vượt giới hạn hỗ trợ."),
        NotificationCode.InvalidPageSize => (400, "Số sản phẩm mỗi trang phải từ 1 đến 20."),
        NotificationCode.InvalidLimit => (400, "Giới hạn sản phẩm phải từ 1 đến 100."),
        NotificationCode.InvalidCursor => (400, "Cursor không hợp lệ. Vui lòng tải lại danh sách."),
        NotificationCode.InvalidInput => (400, "Dữ liệu gửi lên không hợp lệ. Vui lòng kiểm tra lại."),
        NotificationCode.Unauthorized => (401, "Vui lòng đăng nhập để tiếp tục."),
        NotificationCode.Forbidden => (403, "Bạn không có quyền thực hiện thao tác này."),
        NotificationCode.NotFound => (404, "Không tìm thấy dữ liệu yêu cầu."),
        NotificationCode.Conflict => (409, "Dữ liệu bị trùng hoặc thao tác không phù hợp với trạng thái hiện tại."),
        NotificationCode.StaleVersion => (412, "Dữ liệu đã thay đổi. Vui lòng tải lại trước khi lưu."),
        NotificationCode.PreconditionRequired => (428, "Thiếu phiên bản dữ liệu. Vui lòng tải lại trước khi thao tác."),
        NotificationCode.BusinessRule => (422, "Thao tác không đáp ứng quy tắc nghiệp vụ."),
        NotificationCode.DatabaseUnavailable => (503, "Không thể truy cập dữ liệu. Vui lòng thử lại sau."),
        _ => (500, "Có lỗi hệ thống. Vui lòng thử lại sau.")
    };

    public static ApiNotification Notification(NotificationCode code)
        => new((int)code, Describe(code).Message, Describe(code).Status < 400 ? "success" : "error");

    public static IResult Success(object? data, NotificationCode code = NotificationCode.Loaded, string? location = null)
        => location is null ? Results.Json(new ApiSuccess(data, Notification(code)), statusCode: Describe(code).Status)
            : Results.Created(location, new ApiSuccess(data, Notification(code)));

    public static ProblemDetails Problem(NotificationCode code, HttpContext? context = null)
    {
        var definition = Describe(code);
        var problem = new ProblemDetails { Status = definition.Status, Title = code.ToString(), Detail = definition.Message, Instance = context?.Request.Path.Value };
        problem.Extensions["notification"] = Notification(code);
        problem.Extensions["errorCode"] = (int)code;
        if (context is not null) problem.Extensions["traceId"] = context.TraceIdentifier;
        return problem;
    }

    public static IResult Error(NotificationCode code) => Results.Problem(Problem(code));

    public static NotificationCode FromSqlNumber(int number) => number switch
    {
        50201 => NotificationCode.DuplicateCategoryCode, 50202 => NotificationCode.DuplicateCategoryName,
        50203 => NotificationCode.CategoryHasProducts, 50204 => NotificationCode.CategoryHasChildren,
        50205 => NotificationCode.InvalidCategoryParent, 50206 => NotificationCode.CategoryCycle,
        50207 => NotificationCode.CategoryDepthExceeded,
        50001 => NotificationCode.InvalidPage, 50002 => NotificationCode.InvalidPageSize,
        50003 => NotificationCode.InvalidLimit, 50004 => NotificationCode.InvalidCursor,
        50100 => NotificationCode.InvalidInput, 50104 => NotificationCode.NotFound,
        50112 => NotificationCode.StaleVersion, 50109 or 2601 or 2627 or 547 => NotificationCode.Conflict,
        _ => NotificationCode.DatabaseUnavailable
    };

    public static NotificationCode FromStatus(int status) => status switch
    {
        400 => NotificationCode.InvalidInput, 401 => NotificationCode.Unauthorized,
        403 => NotificationCode.Forbidden, 404 => NotificationCode.NotFound,
        409 => NotificationCode.Conflict, 412 => NotificationCode.StaleVersion,
        422 => NotificationCode.BusinessRule, 428 => NotificationCode.PreconditionRequired,
        429 => NotificationCode.RateLimited,
        503 => NotificationCode.DatabaseUnavailable, _ => NotificationCode.InternalError
    };
}
