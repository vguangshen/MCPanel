using System.IO;

namespace MCPanel;

internal static class ExpressProductMigration
{
    private static bool Matches(ExpressApp app, IisProductDeploymentInfo product) =>
        app.Path.TrimEnd('/').Equals(product.ApplicationPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
        PathUtil.PathsEqual(app.Folder, product.PhysicalPath);

    // Keep the IIS cache authoritative for the source. Removing a Plus mapping restores that binding.
    internal static IisProductDeploymentInfo Resolve(ExpressConfiguration settings, IisProductDeploymentInfo product)
    {
        foreach (var site in settings.Sites)
            foreach (var app in site.Applications)
                if (site.Port > 0 && string.Equals(app.ProductId, product.ProductId, StringComparison.OrdinalIgnoreCase)
                    && Matches(app, product))
                    return product with { Port = site.Port, SiteName = site.Name, ApplicationPool = app.Key,
                        Url = $"http://localhost:{site.Port}{app.Path.TrimEnd('/')}/" };
        return product;
    }

    internal static int Prepare(ExpressConfiguration draft, IEnumerable<IisProductDeploymentInfo> products, string source)
    {
        var discovery = ExpressSiteDiscovery.Scan(new[] { source }, new(), new());
        var count = 0;
        foreach (var product in products)
        {
            if (draft.Apps.Any(a => string.Equals(a.ProductId, product.ProductId, StringComparison.OrdinalIgnoreCase)
                && Matches(a, product))) continue;
            var matches = draft.Apps.Where(a => Matches(a, product)).ToArray();
            if (matches.Length > 1) throw new InvalidDataException($"多个网站匹配 {product.ProductId}，请先移除重复应用。");
            var app = matches.SingleOrDefault();
            if (app == null)
            {
                var original = discovery.Candidates.Select(c => c.Site).FirstOrDefault(s =>
                    s.Name.Equals(product.SiteName, StringComparison.OrdinalIgnoreCase));
                app = original?.Applications.FirstOrDefault(a => Matches(a, product));
                if (original == null || app == null)
                    throw new InvalidDataException($"无法核对 {product.ProductId} 的 IIS 应用路径和目录。" +
                        (discovery.Warnings.FirstOrDefault(w => w.Contains(product.SiteName)) ?? "请检查 IIS 配置读取权限。"));
                var target = draft.Sites.FirstOrDefault(s => s.ImportKey == original.ImportKey);
                if (target == null)
                {
                    target = new ExpressSite { Name = original.Name, ImportKey = original.ImportKey, LocalOnly = true,
                        Applications = new() { original.Applications.Single(a => a.Path == "/") } };
                    draft.Sites.Add(target);
                }
                if (app.Path != "/") target.Applications.Add(app);
            }
            if (!string.IsNullOrEmpty(app.ProductId)) throw new InvalidDataException($"{app.Path} 已绑定其他产品。");
            app.ProductId = product.ProductId;
            count++;
        }
        ExpressConfiguration.Parse(draft.Serialize()).ValidateAndAssign(new(), _ => true);
        return count;
    }
}
