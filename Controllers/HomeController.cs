using Dcd.Web.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Dcd.Web.Controllers;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HomeController(PortfolioStore store, AppDbContext db) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index() => View(await store.ReadAsync());

    [HttpGet("/images/uploads/{id:guid}")]
    public async Task<IActionResult> Image(Guid id)
    {
        var image = await db.ContentImages.AsNoTracking().SingleOrDefaultAsync(image => image.Id == id);
        if (image is null) return NotFound();
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(image.Bytes, image.ContentType);
    }
}
