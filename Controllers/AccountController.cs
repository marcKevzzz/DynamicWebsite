using Dcd.Web.Data;
using Dcd.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Dcd.Web.Controllers;

[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AccountController(UserManager<ApplicationUser> users, SignInManager<ApplicationUser> sessions,
    AppDbContext db, IConfiguration configuration, ILogger<AccountController> logger) : Controller
{
    [AllowAnonymous, HttpGet("/account/sign-in")]
    public IActionResult SignIn() => View(new SignInViewModel());

    [AllowAnonymous, HttpPost("/account/sign-in")]
    public async Task<IActionResult> SignIn(SignInViewModel model, string? returnUrl)
    {
        if (!ModelState.IsValid) return View(model);
        var user = await users.FindByEmailAsync(model.Email.Trim());
        if (user is { Active: false } && await users.CheckPasswordAsync(user, model.Password))
        {
            ModelState.AddModelError("", "This account is deactivated. Contact your administrator to restore access.");
            return View(model);
        }
        if (user is { Active: true } &&
            (await sessions.PasswordSignInAsync(user, model.Password, isPersistent: false, lockoutOnFailure: true)).Succeeded)
        {
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var now = DateTime.UtcNow;
                await db.Users.Where(account => account.Id == user.Id &&
                        (account.LastSignInAt == null || account.LastSignInAt < now))
                    .ExecuteUpdateAsync(update => update.SetProperty(account => account.LastSignInAt, now));
                db.SignInHistory.Add(new SignInEntry { UserId = user.Id, OccurredAt = now });
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch
            {
                await sessions.SignOutAsync();
                throw;
            }
            if (await users.IsInRoleAsync(user, "Administrator"))
            {
                TempData["AdminSignedIn"] = true;
                return RedirectToAction("Index", "Admin");
            }
            if (Url.IsLocalUrl(returnUrl)) return LocalRedirect(returnUrl!);
            return RedirectToAction("Index", "Home");
        }
        ModelState.AddModelError("", "The email or password is incorrect.");
        return View(model);
    }

    [Authorize, HttpPost("/account/logout")]
    public async Task<IActionResult> Logout()
    {
        await sessions.SignOutAsync();
        TempData["AdminLoggedOut"] = true;
        return RedirectToAction(nameof(SignIn));
    }

    [AllowAnonymous, HttpGet("/account/sign-up")]
    public IActionResult SignUp() => View(new SignUpViewModel());

    [AllowAnonymous, HttpPost("/account/sign-up")]
    public async Task<IActionResult> SignUp(SignUpViewModel model)
    {
        if (!ModelState.IsValid) return View(model);
        var email = model.Email.Trim();
        var user = new ApplicationUser
        {
            FirstName = model.FirstName.Trim(), LastName = model.LastName.Trim(),
            Email = email, UserName = email, Active = true, JoinedAt = DateTime.UtcNow
        };
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var created = await users.CreateAsync(user, model.Password);
            if (!created.Succeeded)
            {
                AddErrors(created);
                return View(model);
            }
            AddActivity(user, "User registered");
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (DbUpdateException ex) when (IsDuplicate(ex))
        {
            ModelState.AddModelError("", "An account already uses that email address.");
            return View(model);
        }
        if (RecoveryMail.FromConfiguration(configuration) is not null) await SendConfirmationAsync(user, email);
        TempData["AccountNotice"] = "Account created. Sign in to view the portfolio.";
        return RedirectToAction(nameof(SignIn));
    }

    private static ProfileViewModel ProfileFor(ApplicationUser user) => new()
    {
        FirstName = user.FirstName, LastName = user.LastName, Email = user.Email!
    };

    [Authorize, HttpGet("/account/profile")]
    public async Task<IActionResult> Profile()
    {
        var user = await users.GetUserAsync(User);
        return user is not { Active: true } ? Challenge() : View(ProfileFor(user));
    }

    [Authorize, HttpPost("/account/profile")]
    public async Task<IActionResult> Profile(AccountNameViewModel model)
    {
        var user = await users.GetUserAsync(User);
        if (user is not { Active: true }) return Challenge();
        bool dialog = Request.GetTypedHeaders().Accept?.Any(type => type.MediaType.Value == "application/json") == true;
        IActionResult InvalidProfile() => dialog
            ? UnprocessableEntity(new { errors = ModelState.Values.SelectMany(value => value.Errors).Select(error => error.ErrorMessage) })
            : View(ProfileFor(user));
        if (!ModelState.IsValid) return InvalidProfile();
        if (user.FirstName == model.FirstName.Trim() && user.LastName == model.LastName.Trim())
        {
            ModelState.AddModelError("", "No changes to save.");
            return InvalidProfile();
        }
        user.FirstName = model.FirstName.Trim();
        user.LastName = model.LastName.Trim();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            AddErrors(updated);
            return InvalidProfile();
        }
        AddActivity(user, "Profile updated");
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        if (dialog) return Json(new { firstName = user.FirstName, lastName = user.LastName });
        TempData["AccountNotice"] = "Your profile has been saved.";
        return RedirectToAction(nameof(Profile));
    }

    private void AddActivity(ApplicationUser user, string action) =>
        ActivityLog.Add(db, action, $"{user.FirstName} {user.LastName}", "users", user.Email!);

    private static bool IsDuplicate(DbUpdateException ex) => ex.InnerException is SqlException { Number: 2601 or 2627 };
    private void AddErrors(IdentityResult result)
    {
        foreach (var error in result.Errors) ModelState.AddModelError("", error.Description);
    }

    private async Task<bool> SendConfirmationAsync(ApplicationUser user, string email)
    {
        var token = await users.GenerateEmailConfirmationTokenAsync(user);
        return await SendMail(email, Url.Action(nameof(ConfirmEmail), new { email, token })!, "Confirm your dcd. email");
    }

    private async Task<bool> SendMail(string email, string path, string subject)
    {
        var mail = RecoveryMail.FromConfiguration(configuration);
        if (mail?.Origin is null) return false;
        try { await mail.SendAsync(email, path, subject, "Open this link to continue.", HttpContext.RequestAborted); return true; }
        catch (System.Net.Mail.SmtpException ex) { logger.LogWarning("Mail delivery failed with status {Status}", ex.StatusCode); return false; }
    }

    [Authorize, HttpGet("/account/confirm-email")]
    public IActionResult ConfirmEmail(ConfirmEmailViewModel model) => ModelState.IsValid ? View(model) : BadRequest();

    [Authorize, HttpPost("/account/confirm-email"), ActionName(nameof(ConfirmEmail))]
    public async Task<IActionResult> ConfirmAddress([FromForm] ConfirmEmailViewModel model)
    {
        if (!ModelState.IsValid) return View("ConfirmEmail", model);
        var user = await users.GetUserAsync(User);
        if (user is null) return Challenge();
        if (!string.Equals(user.Email, model.Email, StringComparison.OrdinalIgnoreCase)) return BadRequest();
        var result = await users.ConfirmEmailAsync(user, model.Token);
        if (!result.Succeeded) { AddErrors(result); return View("ConfirmEmail", model); }
        return RedirectToAction(nameof(Profile));
    }

    [AllowAnonymous, HttpGet("/account/forgot-password")]
    public IActionResult ForgotPassword() => View(new ForgotPasswordViewModel());

    [AllowAnonymous, HttpPost("/account/forgot-password"), EnableRateLimiting("recovery")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);
        var mail = RecoveryMail.FromConfiguration(configuration);
        if (mail is null) { ModelState.AddModelError("", "Email recovery is unavailable."); return View(model); }
        var email = model.Email.Trim();
        var user = await users.FindByEmailAsync(email);
        if (user is { Active: true, Email: not null })
        {
            var code = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultEmailProvider, "PasswordRecovery");
            try
            {
                await mail.SendTextAsync(user.Email, "Your dcd. password reset code",
                    $"Your six-digit password reset code is {code}. Enter it on the reset page. If you did not request this, ignore this email.",
                    HttpContext.RequestAborted);
            }
            catch (System.Net.Mail.SmtpException ex)
            {
                logger.LogWarning("Recovery mail delivery failed with status {Status}", ex.StatusCode);
            }
        }
        TempData["RecoveryEmail"] = email;
        return RedirectToAction(nameof(ResetPassword));
    }

    [AllowAnonymous, HttpGet("/account/reset-password")]
    public IActionResult ResetPassword() => View(new ResetPasswordViewModel { Email = TempData["RecoveryEmail"] as string ?? "" });

    [AllowAnonymous, HttpPost("/account/reset-password"), EnableRateLimiting("recovery")]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);
        var user = await users.FindByEmailAsync(model.Email.Trim());
        if (user is not { Active: true } ||
            !await users.VerifyUserTokenAsync(user, TokenOptions.DefaultEmailProvider, "PasswordRecovery", model.Code))
        {
            ModelState.AddModelError("", "The code is invalid or expired. Request a new code and try again.");
            return View(model);
        }
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var result = await users.ResetPasswordAsync(user, token, model.Password);
        if (!result.Succeeded) { AddErrors(result); return View(model); }
        TempData["AccountNotice"] = "Password changed. Sign in with your new password.";
        return RedirectToAction(nameof(SignIn));
    }

    [HttpGet("/account/terms")]
    public IActionResult Terms() => View();

}
