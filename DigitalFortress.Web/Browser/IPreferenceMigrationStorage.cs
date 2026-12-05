namespace DigitalFortress.Web.Browser;

public sealed record PreferenceMigration(string Scope, string Id, bool Value);

public interface IPreferenceMigrationStorage
{
    Task<PreferenceMigration?> ClaimAsync(string scope);
    Task CompleteAsync(string id);
}
