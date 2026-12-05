namespace DigitalFortress.Web.Browser;

public sealed record PreferenceMigration(string Scope, string Id, bool Value);

public interface IPreferenceMigrationStorage
{
    Task AbandonForeignAsync(string account);
    Task<PreferenceMigration?> ClaimAsync(string scope, string account);
    Task CompleteAsync(string id);
}
