namespace Loom.Core.People;

/// <summary>
/// One person of the user's own list: the user's data, not configuration, kept
/// in the store and isolated by owner. The capture looks a name up by its alias first.
/// </summary>
/// <param name="Id">The person's id.</param>
/// <param name="Alias">The one word the user types for the person ("Ele"), unique among the user's people ignoring case.</param>
/// <param name="Name">The person's name, given name first ("Elena Rossi").</param>
/// <param name="Address">The person's e-mail address, which the meeting match and the calendar's attendee filter use.</param>
public sealed record Person(PersonId Id, string Alias, string Name, string Address);
