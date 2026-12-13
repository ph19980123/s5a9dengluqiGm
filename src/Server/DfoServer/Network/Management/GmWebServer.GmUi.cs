using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    // 只读首版的 GM 页面白名单：全部来自 GmWeb/gm 的内嵌资源，不从磁盘读文件，也不接受相对路径。
    // login.* 三件套是登录页自身的同源资源（CSS/JS 不内联、不走外链）。
    static readonly Dictionary<string, string> GmPageContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["index.html"] = "text/html; charset=utf-8",
        ["app.js"] = "text/javascript; charset=utf-8",
        ["gm-api-adapter.js"] = "text/javascript; charset=utf-8",
        ["request-state.js"] = "text/javascript; charset=utf-8",
        ["styles.css"] = "text/css; charset=utf-8",
        ["workbench.css"] = "text/css; charset=utf-8",
        ["polish.css"] = "text/css; charset=utf-8",
        ["theme.css"] = "text/css; charset=utf-8",
        ["login.html"] = "text/html; charset=utf-8",
        ["login.css"] = "text/css; charset=utf-8",
        ["login.js"] = "text/javascript; charset=utf-8"
    };

    // /gm/ 是页面根路径；子资源与页面同源，写接口仍由请求边界校验 X-GM-Request: 1。
    // 认证全部在请求边界完成：/gm/login 的发挑战与校验响应都不经过路由（口令明文不进网络）。
    static void MapGmUi(WebApplication app, string? gmToken = null, string? gmRegisterToken = null)
    {
        _ = gmToken;
        _ = gmRegisterToken;
        app.MapGet("/gm/{**path}", (HttpContext http, string? path) => GmPage(http, path));
    }

    static IResult GmPage(HttpContext http, string? path)
    {
        string file = string.IsNullOrEmpty(path) ? "index.html" : path;
        if (file.Contains('/') || file.Contains('\\') || file.Contains("..", StringComparison.Ordinal) ||
            !GmPageContentTypes.TryGetValue(file, out string? contentType))
            return Results.NotFound();
        string body = Assets.Text("gm." + file);
        // 工作台页面带一行身份标识：管理员会话 / 本机直连 / 仅注册令牌（仅注册进不到页面，边界已挡回登录页）。
        if (string.Equals(file, "index.html", StringComparison.OrdinalIgnoreCase) &&
            body.Contains("</head>", StringComparison.OrdinalIgnoreCase))
            body = body.Replace("</head>", GmScopeBadge(http) + "</head>", StringComparison.OrdinalIgnoreCase);
        return Results.Text(body, contentType);
    }

    static string GmScopeBadge(HttpContext http)
    {
        string scope = http.Items[GmScopeItem] as string == GmScopeRegister ? "仅注册令牌"
            : http.Items[GmUserItem] is string user && user.Length > 0 ? "管理员 " + user
            : "本机直连（免令牌）";
        return "<style>#s5a9-gm-scope{position:fixed;right:12px;bottom:10px;z-index:9999;padding:3px 9px;" +
            "border-radius:999px;background:#1f2937;color:#e5e7eb;font:12px/1.6 system-ui,-apple-system,'Segoe UI',sans-serif;" +
            "opacity:.72;pointer-events:none}</style>" +
            "<div id=\"s5a9-gm-scope\" title=\"当前身份\">当前身份：" + scope + "</div>";
    }

    // 登录页：同源静态资源（login.html/login.css/login.js），由 login.js 调 /gm/login 取挑战并提交 proof；
    // 页面本身不含任何口令字段的明文提交路径，也没有内联脚本（CSP 只给 'self'）。
    internal static string GmLoginPage()
    {
        try
        {
            return Assets.Text("gm.login.html");
        }
        catch (InvalidDataException)
        {
            return "<!doctype html><meta charset=\"utf-8\"><title>S5A9 GM 登录</title>" +
                "<body style=\"background:#0f172a;color:#e5e7eb;font:15px system-ui\"><p style=\"margin:60px\">" +
                "登录页资源缺失（程序集未内嵌 gm.login.html），请在服务器上检查部署产物。</p>";
        }
    }
}
