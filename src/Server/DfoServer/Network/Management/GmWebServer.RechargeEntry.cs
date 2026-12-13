using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

// 两个网页端口的职责彻底分开：
//   · 充值端口（默认 15104，HTTP）：只服务充值页。`/` 和旧的内嵌链接 `/index.html` 302 到真正的充值路由，
//     查询串里的 `ticket` / `ticketKey` 原样带过去；`/gm`、`/api`、`/launcher` 在这里直接 404
//     ——"这个端口没有这个功能"，既不是跳转，也不是 403 空白页。
//   · GM 端口（默认 23103，HTTPS）：TLS + 登录闸门 + 全部 `/api/*`，完全不受这里影响。
// 这个中间件必须注册在管理面边界之前：边界会把非管理端口上的非客户端路径判 403，
// 那样 `/` 会变成 403 空白页，`/gm/` 也不会是干净的 404。
internal static partial class GmWebServer
{
    internal const string GmRoot = "/gm";

    // 只认 GM 控制台子树（按路径段匹配：`/gmx`、`/gm-x` 不算）。
    // `/api/*`、`/launcher` 仍交给管理面边界判 403 —— 那是既有的"端口拆分即拒绝"口径，不在这里放大成 404。
    internal static bool IsGmConsolePath(PathString path) =>
        path.StartsWithSegments(GmRoot, StringComparison.OrdinalIgnoreCase);

    // 端口根（和旧链接 `/index.html`）就是充值页入口。
    internal static bool IsRechargeEntryPath(PathString path) =>
        path.Equals("/", StringComparison.Ordinal) ||
        path.Equals("/index.html", StringComparison.OrdinalIgnoreCase);

    // 查询串原样保留：充值页靠 `?ticket=<token>&ticketKey=<key>` 工作。
    internal static string RechargeEntryTarget(string? query) =>
        string.IsNullOrEmpty(query) || query == "?" ? RechargeRoot : RechargeRoot + query;

    const string NoGmHereText = "404 这个端口只提供充值网页，没有 GM 工作台；GM 工作台在另外的端口上。\n";

    static Func<HttpContext, RequestDelegate, Task> RechargePortOnly(int rechargePort) =>
        async (context, next) =>
        {
            if (context.Connection.LocalPort != rechargePort)
            {
                await next(context);
                return;
            }

            bool head = HttpMethods.IsHead(context.Request.Method);
            bool read = head || HttpMethods.IsGet(context.Request.Method);
            if (IsGmConsolePath(context.Request.Path))
            {
                SealedReply(context, StatusCodes.Status404NotFound, "text/plain; charset=utf-8");
                if (!head) await context.Response.WriteAsync(NoGmHereText, context.RequestAborted);
                return;
            }

            if (read && IsRechargeEntryPath(context.Request.Path))
            {
                SealedReply(context, StatusCodes.Status302Found, null);
                context.Response.Headers.Location = RechargeEntryTarget(context.Request.QueryString.Value);
                return;
            }

            await next(context);
        };

    // 这一层不经过管理面边界，安全头在这里补齐，口径与边界一致。
    static void SealedReply(HttpContext context, int status, string? contentType)
    {
        context.Response.StatusCode = status;
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
        if (contentType is not null) context.Response.ContentType = contentType;
    }
}
