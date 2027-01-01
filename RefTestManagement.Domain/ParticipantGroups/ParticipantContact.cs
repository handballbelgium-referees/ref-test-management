using System.ComponentModel.DataAnnotations;
using Handball.Belgium.RefTestManagement.Domain.Privacy;

namespace Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

/// <summary>Contains no user input. Safe to translate by code at the staff boundary.</summary>
public sealed class ParticipantGroupException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>One copy of contact details. Comparison keys are for review, never a person identifier.</summary>
public sealed record ParticipantContact
{
    private ParticipantContact(string firstName, string lastName, string email)
    {
        FirstName = firstName;
        LastName = lastName;
        Email = email;
    }

    public string FirstName { get; }
    public string LastName { get; }
    public string Email { get; }
    public string NameKey => $"{Fold(FirstName)}\n{Fold(LastName)}";
    public string MailboxKey => PrivacyWithdrawalChallenge.NormalizeEmail(Email);

    public static ParticipantContact Create(string firstName, string lastName, string email)
    {
        var address = Text(email);
        if (!new EmailAddressAttribute().IsValid(address) || address.Any(char.IsWhiteSpace))
            throw new ParticipantGroupException("GROUP_INVALID");
        return new ParticipantContact(Text(firstName), Text(lastName), address);
    }

    internal static string Text(string value, int limit = 256)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || value.Trim().Length > limit)
            throw new ParticipantGroupException("GROUP_INVALID");
        try
        {
            _ = value.IsNormalized();
        }
        catch (ArgumentException)
        {
            throw new ParticipantGroupException("GROUP_INVALID");
        }
        return value.Trim();
    }

    private static string Fold(string name) =>
        string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Normalize().ToUpperInvariant();

    public override string ToString() => nameof(ParticipantContact);
}
