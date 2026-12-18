using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Web;

namespace ExternalConnectors.OP;

public class OnePasswordCliException(string message, string arguments) : Exception(message)
{
	public string Arguments { get; set; } = arguments;
}

/// <summary>Credentials resolved from a 1Password item.</summary>
public sealed record OnePasswordCredential(string Username, string Password, string Domain, string PrivateKey);

/// <summary>A parsed <c>op://vault/item?account=account</c> reference.</summary>
public sealed record OnePasswordReference(string? Account, string? Vault, string Item)
{
	public string CacheKey => $"{Account}|{Vault}|{Item}".ToLowerInvariant();

	/// <summary>
	/// Parses <c>op://vault/item</c>, <c>op:///item</c> and <c>op://vault/item?account=name</c>.
	/// A trailing field segment, as in a 1Password "secret reference" (<c>op://vault/item/password</c>),
	/// is ignored, because the whole item is read. Vault and item keep their case and may contain spaces.
	/// </summary>
	public static OnePasswordReference Parse(string input)
	{
		const string scheme = "op://";
		var text = (input ?? string.Empty).Trim();
		if (!text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
			throw new OnePasswordCliException($"'{input}' is not a 1Password reference. Expected op://vault-name/item-name", input ?? string.Empty);

		text = text[scheme.Length..];
		string? account = null;
		var queryStart = text.IndexOf('?');
		if (queryStart >= 0)
		{
			account = HttpUtility.ParseQueryString(text[queryStart..])["account"];
			text = text[..queryStart];
		}

		var segments = text.Split('/');
		if (segments.Length < 2 || string.IsNullOrWhiteSpace(segments[1]))
			throw new OnePasswordCliException($"'{input}' has no item name. Expected op://vault-name/item-name", input ?? string.Empty);

		var vault = WebUtility.UrlDecode(segments[0]).Trim();
		var item = WebUtility.UrlDecode(segments[1]).Trim();
		return new OnePasswordReference(
			string.IsNullOrWhiteSpace(account) ? null : account.Trim(),
			string.IsNullOrEmpty(vault) ? null : vault,
			item);
	}

	public override string ToString() =>
		$"op://{Vault}/{Item}" + (Account is null ? string.Empty : $"?account={Account}");
}

/// <summary>
/// Reads credentials with the 1Password CLI (op.exe).
/// Items are cached in memory for the lifetime of the process, so the 1Password app asks the user to
/// authorize only once (see <see cref="SignInAndPreload"/>), not on every connection.
/// </summary>
public static class OnePasswordCli
{
	private const string OnePasswordCliExecutable = "op.exe";
	private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(3);

	// Username / password purpose metadata is used on Login category item fields
	private const string UserNamePurpose = "USERNAME";
	private const string PasswordPurpose = "PASSWORD";

	// Server category items (and perhaps others) do have a built-in username/password field but don't have the `purpose` set
	// and because it's a built-in field this can't be set afterwards.
	// We use the label for as fallback because that can be user-modified to fit this convention in all cases.
	private const string UserNameLabel = "username";
	private const string PasswordLabel = "password";

	private const string StringType = "STRING";
	private const string ConcealedType = "CONCEALED";
	private const string SshKeyType = "SSHKEY";
	private const string DomainLabel = "domain";

	private record VaultUrl(string Label, string Href);

	private record VaultField(string Id, string Label, string Type, string Purpose, string Value);

	private record VaultItem(VaultUrl[]? Urls, VaultField[]? Fields);

	private static readonly JsonSerializerOptions JsonSerializerOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase
	};

	private static readonly ConcurrentDictionary<string, OnePasswordCredential> Cache = new();

	// Serializes op.exe calls: a connection opened while the startup preload is still waiting for
	// the user to authorize waits for it and then reads the cache, instead of raising a second prompt.
	private static readonly object CliLock = new();

	private static string? _resolvedExecutable;

	/// <summary>Legacy entry point used by the protocols. Reads from the cache when possible.</summary>
	public static void ReadPassword(string input, out string username, out string password, out string domain, out string privateKey)
	{
		var credential = GetCredential(input);
		username = credential.Username;
		password = credential.Password;
		domain = credential.Domain;
		privateKey = credential.PrivateKey;
	}

	/// <summary>Returns the credential for a reference, from the cache or else from 1Password.</summary>
	public static OnePasswordCredential GetCredential(string input)
	{
		var reference = OnePasswordReference.Parse(input);
		if (Cache.TryGetValue(reference.CacheKey, out var cached))
			return cached;

		lock (CliLock)
		{
			if (Cache.TryGetValue(reference.CacheKey, out cached))
				return cached;

			var credential = ItemGet(reference);
			Cache[reference.CacheKey] = credential;
			return credential;
		}
	}

	/// <summary>
	/// Signs in once for every account used by the references, then reads every item into the cache.
	/// Meant to run on a background thread at startup. Returns one message per reference that failed.
	/// </summary>
	public static IReadOnlyList<OnePasswordCliException> SignInAndPreload(IEnumerable<string> references)
	{
		var errors = new List<OnePasswordCliException>();
		var parsed = new List<OnePasswordReference>();
		foreach (var input in references.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase))
		{
			try
			{
				parsed.Add(OnePasswordReference.Parse(input));
			}
			catch (OnePasswordCliException ex)
			{
				errors.Add(ex);
			}
		}

		var pending = parsed.Where(r => !Cache.ContainsKey(r.CacheKey))
		                    .GroupBy(r => r.CacheKey).Select(g => g.First()).ToList();
		if (pending.Count == 0)
			return errors;

		lock (CliLock)
		{
			foreach (var account in pending.Select(r => r.Account).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				try
				{
					SignIn(account);
				}
				catch (OnePasswordCliException ex)
				{
					// Without a session every item of this account would fail the same way: report once.
					errors.Add(ex);
					pending.RemoveAll(r => string.Equals(r.Account, account, StringComparison.OrdinalIgnoreCase));
				}
			}

			foreach (var reference in pending)
			{
				try
				{
					Cache[reference.CacheKey] = ItemGet(reference);
				}
				catch (OnePasswordCliException ex)
				{
					errors.Add(new OnePasswordCliException($"{reference}: {ex.Message}", ex.Arguments));
				}
			}
		}

		return errors;
	}

	/// <summary>Forgets every cached credential, e.g. after a password was changed in 1Password.</summary>
	public static void ClearCache() => Cache.Clear();

	public static int CachedItemCount => Cache.Count;

	/// <summary>
	/// Makes sure the CLI is authorized. If it is not, <c>op signin</c> makes the 1Password app show its
	/// unlock / Windows Hello prompt. Requires "Integrate with 1Password CLI" in the 1Password app, or a
	/// service account token in OP_SERVICE_ACCOUNT_TOKEN.
	/// </summary>
	public static void SignIn(string? account = null)
	{
		var accountArgs = string.IsNullOrEmpty(account) ? new List<string>() : ["--account", account];

		if (RunCommand([.. accountArgs, "whoami"], out _, out _) == 0)
			return;

		var args = new List<string> { "signin" };
		args.AddRange(accountArgs);
		if (RunCommand(args, out _, out var error) != 0)
		{
			throw new OnePasswordCliException(
				$"Sign-in to 1Password failed: {error.Trim()} " +
				"Make sure the 1Password app is running and that Settings > Developer > \"Integrate with 1Password CLI\" is turned on.",
				CommandLine(args));
		}
	}

	private static OnePasswordCredential ItemGet(OnePasswordReference reference)
	{
		var args = new List<string> { "item", "get", reference.Item };

		if (!string.IsNullOrEmpty(reference.Account))
		{
			args.Add("--account");
			args.Add(reference.Account);
		}

		if (!string.IsNullOrEmpty(reference.Vault))
		{
			args.Add("--vault");
			args.Add(reference.Vault);
		}

		args.Add("--format");
		args.Add("json");

		var commandLine = CommandLine(args);
		if (RunCommand(args, out var output, out var error) != 0)
			throw new OnePasswordCliException($"Error running op item get: {error.Trim()}", commandLine);

		VaultItem item;
		try
		{
			item = JsonSerializer.Deserialize<VaultItem>(output, JsonSerializerOptions) ??
			       throw new OnePasswordCliException("1Password returned null", commandLine);
		}
		catch (JsonException ex)
		{
			throw new OnePasswordCliException($"Unexpected output from 1Password: {ex.Message}", commandLine);
		}

		var username = FindField(item, UserNamePurpose, UserNameLabel, StringType);
		var password = FindField(item, PasswordPurpose, PasswordLabel, ConcealedType);
		var privateKey = item.Fields?.FirstOrDefault(x => x.Type == SshKeyType)?.Value ?? string.Empty;
		var domain = item.Fields?.FirstOrDefault(x => x.Type == StringType &&
		                 string.Equals(x.Label, DomainLabel, StringComparison.InvariantCultureIgnoreCase))?.Value ?? string.Empty;
		if (string.IsNullOrEmpty(password) && string.IsNullOrEmpty(privateKey))
		{
			throw new OnePasswordCliException("No secret found in 1Password. At least fields with labels username/password or a SshKey are expected.", commandLine);
		}

		return new OnePasswordCredential(username, password, domain, privateKey);
	}

	private static string FindField(VaultItem item, string purpose, string fallbackLabel, string fallbackType)
	{
		bool Matches(VaultField x, string? value) =>
			(x.Type == StringType || x.Type == fallbackType) &&
			string.Equals(value, fallbackLabel, StringComparison.InvariantCultureIgnoreCase);

		return item.Fields?.FirstOrDefault(x => x.Purpose == purpose)?.Value ??
		       item.Fields?.FirstOrDefault(x => Matches(x, x.Id))?.Value ??
		       item.Fields?.FirstOrDefault(x => Matches(x, x.Label))?.Value ??
		       string.Empty;
	}

	private static string CommandLine(IEnumerable<string> args) =>
		OnePasswordCliExecutable + " " + string.Join(' ', args);

	/// <summary>Finds op.exe on PATH or in the folders the 1Password installers and winget use.</summary>
	private static string ResolveExecutable()
	{
		if (_resolvedExecutable != null)
			return _resolvedExecutable;

		var candidates = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
			.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
			.Select(dir => Path.Combine(dir.Trim('"'), OnePasswordCliExecutable))
			.Concat([
				Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", OnePasswordCliExecutable),
				Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "1Password CLI", OnePasswordCliExecutable),
				Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "1Password CLI", OnePasswordCliExecutable),
			]);

		foreach (var candidate in candidates)
		{
			try
			{
				if (File.Exists(candidate))
					return _resolvedExecutable = candidate;
			}
			catch (ArgumentException)
			{
				// malformed PATH entry
			}
		}

		throw new OnePasswordCliException(
			"The 1Password CLI (op.exe) was not found. Install it (winget install AgileBits.1Password.CLI) or add its folder to PATH.",
			OnePasswordCliExecutable);
	}

	private static int RunCommand(IReadOnlyCollection<string> arguments, out string output, out string error)
	{
		var processStartInfo = new ProcessStartInfo
		{
			FileName = ResolveExecutable(),
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};

		foreach (var argument in arguments)
		{
			processStartInfo.ArgumentList.Add(argument);
		}

		using var process = new Process();
		process.StartInfo = processStartInfo;
		try
		{
			process.Start();
		}
		catch (Win32Exception ex)
		{
			throw new OnePasswordCliException($"Could not start the 1Password CLI: {ex.Message}", CommandLine(arguments));
		}

		// op must never wait for terminal input it cannot get: it fails instead.
		process.StandardInput.Close();
		var stdout = process.StandardOutput.ReadToEndAsync();
		var stderr = process.StandardError.ReadToEndAsync();
		if (!process.WaitForExit(CommandTimeout))
		{
			try { process.Kill(true); } catch (InvalidOperationException) { }
			throw new OnePasswordCliException("1Password did not answer in time (was the authorization prompt dismissed?)", CommandLine(arguments));
		}

		output = stdout.GetAwaiter().GetResult();
		error = stderr.GetAwaiter().GetResult();
		return process.ExitCode;
	}
}
