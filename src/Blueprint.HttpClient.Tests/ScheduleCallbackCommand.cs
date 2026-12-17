using Blueprint.Model;
using Blueprint.Model.Attributes;

namespace Blueprint.HttpClient.Tests;

/// <summary>
/// How urgently a callback is wanted.
/// </summary>
public enum CallbackUrgency
{
    /// <summary>Whenever is convenient.</summary>
    Routine,

    /// <summary>As soon as possible.</summary>
    Urgent,
}

/// <summary>
/// Schedules a callback, carrying a value of each type a host parses from a header or a cookie, so a test can read how the
/// client writes each one. Called through <see cref="LocalOperationsApi"/>.
/// </summary>
[RootLink("/callbacks")]
[HttpPost]
[AllowAnonymous]
public partial class ScheduleCallbackCommand : ICommand<string>
{
    /// <summary>Gets or sets the amount the callback is about.</summary>
    [FromHeader("X-Amount")]
    public decimal Amount { get; set; }

    /// <summary>Gets or sets when the callback is wanted.</summary>
    [FromHeader("X-At")]
    public DateTimeOffset At { get; set; }

    /// <summary>Gets or sets the local day the callback was asked for on.</summary>
    [FromHeader("X-Requested-On")]
    public DateTime RequestedOn { get; set; }

    /// <summary>Gets or sets whether the caller may be called on a mobile number.</summary>
    [FromHeader("X-Mobile")]
    public bool Mobile { get; set; }

    /// <summary>Gets or sets how urgently the callback is wanted.</summary>
    [FromHeader("X-Urgency")]
    public CallbackUrgency Urgency { get; set; }

    /// <summary>Gets or sets the caller's account.</summary>
    [FromHeader("X-Account")]
    public Guid Account { get; set; }

    /// <summary>Gets or sets how many attempts to make, when the caller has a preference.</summary>
    [FromHeader("X-Attempts")]
    public int? Attempts { get; set; }

    /// <summary>Gets or sets the share of the caller's day already booked.</summary>
    [FromCookie("booked")]
    public double Booked { get; set; }

    /// <summary>Gets or sets the caller's display name.</summary>
    [FromCookie("display-name")]
    public string? DisplayName { get; set; }

    /// <summary>Gets or sets the number to call.</summary>
    public string? Number { get; set; }
}
