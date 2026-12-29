using System.IO;
using Cooldown.Account;
using Cooldown.Desktop.Commands;

namespace Cooldown.Desktop.ViewModels;

public enum AccountStep
{
    SignIn,
    Register,
    Verify,
    ForgotPassword,
    ResetPassword,
    ChooseDevice,
    SignedIn,
    Delete
}

/// <summary>
/// The account window: one step at a time, from signing up to managing the subscription.
/// </summary>
public sealed class AccountViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan PaymentPollInterval = TimeSpan.FromSeconds(5);
    private const int PaymentPolls = 120;
    private const int MinPasswordLength = 10;
    private readonly AccountClient? _client;
    private readonly Action<Uri> _openUrl;
    private readonly CancellationTokenSource _closing = new();
    private AccountStep _step;
    private AccountStatus? _status;
    private string _email = string.Empty;
    private string _password = string.Empty;
    private string _code = string.Empty;
    private string? _error;
    private string? _info;
    private bool _isBusy;
    private bool _isWaitingForPayment;
    private IReadOnlyList<AccountDevice> _devices = [];

    /// <param name="client">Null in builds without a server.</param>
    public AccountViewModel(AccountClient? client, Action<Uri> openUrl)
    {
        _client = client;
        _openUrl = openUrl;
        _step = IsSignedIn ? AccountStep.SignedIn : AccountStep.SignIn;
        _email = client?.Email ?? string.Empty;

        ShowCommand = new RelayCommand(_ => Show());
        GoToCommand = new RelayCommand(step => GoTo(Enum.Parse<AccountStep>((string)step!)));
        BackCommand = new RelayCommand(_ => GoTo(IsSignedIn ? AccountStep.SignedIn : AccountStep.SignIn));
        ContinueCommand = Busy(_ => ContinueAsync());
        ResendCodeCommand = Busy(async _ =>
        {
            await (Step == AccountStep.Verify ? Client.ResendCodeAsync(Email) : Client.ForgotPasswordAsync(Email));
            Info = "A new code is on its way.";
        });
        ReplaceDeviceCommand = Busy(device => SignInAsync(((AccountDevice)device!).Id));
        SignOutCommand = Busy(async _ =>
        {
            await Client.SignOutAsync();
            _status = null;
            GoTo(AccountStep.SignIn);
        });
        SubscribeCommand = Busy(async _ =>
        {
            _openUrl(await Client.GetCheckoutUrlAsync());
            _ = WaitForPaymentAsync();
        });
        ManageCommand = Busy(async _ => _openUrl(await Client.GetBillingPortalUrlAsync()));
    }

    public event EventHandler? ShowRequested;

    /// <summary>
    /// Raised when the typed password must be cleared, because a password box cannot be bound.
    /// </summary>
    public event EventHandler? PasswordCleared;

    public RelayCommand ShowCommand { get; }

    public RelayCommand GoToCommand { get; }

    public RelayCommand BackCommand { get; }

    public AsyncRelayCommand ContinueCommand { get; }

    public AsyncRelayCommand ResendCodeCommand { get; }

    public AsyncRelayCommand ReplaceDeviceCommand { get; }

    public AsyncRelayCommand SignOutCommand { get; }

    public AsyncRelayCommand SubscribeCommand { get; }

    public AsyncRelayCommand ManageCommand { get; }

    public bool IsAvailable => _client != null;

    public bool IsSignedIn => _client?.IsSignedIn == true;

    public bool CanStartLocks => _client == null || _client.Entitlement != null;

    public bool HasSubscription => CanStartLocks && CurrentStatus is not ("trial" or "none");

    public bool CanSubscribe => IsSignedIn && !HasSubscription;

    public AccountStep Step
    {
        get => _step;
        private set
        {
            SetProperty(ref _step, value);
            foreach (var name in new[] { nameof(Title), nameof(Explanation), nameof(ContinueText), nameof(AsksEmail), nameof(AsksPassword), nameof(AsksCode), nameof(PasswordLabel) })
            {
                OnPropertyChanged(name);
            }
        }
    }

    public string Title => Step switch
    {
        AccountStep.SignIn => "Sign in",
        AccountStep.Register => "Create an account",
        AccountStep.Verify => "Check your email",
        AccountStep.ForgotPassword => "Forgot your password?",
        AccountStep.ResetPassword => "Choose a new password",
        AccountStep.ChooseDevice => "Too many computers",
        AccountStep.Delete => "Delete your account?",
        _ => "Your account"
    };

    public string Explanation => Step switch
    {
        AccountStep.SignIn => "Your account lets you start locks on up to three computers.",
        AccountStep.Register => "You get a free trial, and no card is needed.",
        AccountStep.Verify => $"We sent a code to {Email}. Enter it within 15 minutes.",
        AccountStep.ForgotPassword => "We send you a code, so that you can choose a new password.",
        AccountStep.ResetPassword => $"If {Email} has an account, a code is on its way. Your computers are signed out when you change the password.",
        AccountStep.ChooseDevice => "Your account is in use on three computers. Choose one to sign out.",
        AccountStep.Delete => "This removes your account and cancels your subscription right away. It cannot be undone. An active lock keeps running until it ends.",
        _ => StatusText
    };

    public string ContinueText => Step switch
    {
        AccountStep.SignIn => "Sign in",
        AccountStep.Register => "Create account",
        AccountStep.Verify => "Confirm",
        AccountStep.ForgotPassword => "Send code",
        AccountStep.ResetPassword => "Change password",
        AccountStep.Delete => "Delete account",
        _ => string.Empty
    };

    public string PasswordLabel => Step switch
    {
        AccountStep.Register => $"Password (at least {MinPasswordLength} characters)",
        AccountStep.ResetPassword => $"New password (at least {MinPasswordLength} characters)",
        _ => "Password"
    };

    public bool AsksEmail => Step is AccountStep.SignIn or AccountStep.Register or AccountStep.ForgotPassword;

    public bool AsksPassword => Step is AccountStep.SignIn or AccountStep.Register or AccountStep.ResetPassword or AccountStep.Delete;

    public bool AsksCode => Step is AccountStep.Verify or AccountStep.ResetPassword;

    public string Email
    {
        get => _email;
        set => SetProperty(ref _email, value);
    }

    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }

    public string Code
    {
        get => _code;
        set => SetProperty(ref _code, value);
    }

    public string? Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    public string? Info
    {
        get => _info;
        private set => SetProperty(ref _info, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public IReadOnlyList<AccountDevice> Devices
    {
        get => _devices;
        private set => SetProperty(ref _devices, value);
    }

    /// <summary>
    /// The text on the account button in the main window.
    /// </summary>
    public string Summary => !IsSignedIn ? "Sign in" : !CanStartLocks ? "Subscribe" : CurrentStatus == "trial" ? "Free trial" : "Account";

    public string StatusText
    {
        get
        {
            if (!IsSignedIn)
            {
                return string.Empty;
            }

            var ends = _status?.AccessEndsAt?.ToLocalTime().ToString("d MMMM yyyy");
            return CurrentStatus switch
            {
                _ when !CanStartLocks && _status == null => "Cooldown has been offline for too long. Connect to the internet to start new locks.",
                _ when !CanStartLocks && _status!.Entitled => "Check that the date and time on this computer are right, and then restart Cooldown.",
                _ when !CanStartLocks => "Your trial or subscription has ended. Subscribe to start new locks.",
                "trial" when ends != null => $"Your free trial lasts until {ends}. If you subscribe now, you keep the days that are left.",
                "trial" => "You are on a free trial.",
                "past_due" => "Your last payment did not go through. Update your card to keep your subscription.",
                _ when ends != null => $"Your subscription is canceled and lasts until {ends}.",
                _ when _status?.RenewsAt is { } renews => $"Your subscription is active and renews on {renews.ToLocalTime():d MMMM yyyy}.",
                _ => "Your subscription is active."
            };
        }
    }

    private AccountClient Client => _client ?? throw new InvalidOperationException("This build has no account server.");

    private string? CurrentStatus => _client?.Entitlement?.Status ?? _status?.Status;

    public void Show()
    {
        if (IsAvailable)
        {
            ShowRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Keeps the permission fresh for as long as the app runs.
    /// </summary>
    public void Start()
    {
        if (_client != null)
        {
            _ = KeepUpdatedAsync();
        }
    }

    public void Dispose()
    {
        _closing.Cancel();
        _client?.Dispose();
    }

    private async Task ContinueAsync()
    {
        Email = Email.Trim();
        Code = Code.Trim();
        if (AsksEmail && !Email.Contains('@'))
        {
            Error = "Enter your email address.";
            return;
        }

        if (Step is (AccountStep.Register or AccountStep.ResetPassword) && Password.Length is < MinPasswordLength or > 128)
        {
            Error = $"Choose a password with at least {MinPasswordLength} characters.";
            return;
        }

        if (AsksCode && (Code.Length != 8 || !Code.All(char.IsAsciiDigit)))
        {
            Error = "Enter the 8 digits from the email.";
            return;
        }

        switch (Step)
        {
            case AccountStep.SignIn:
                await SignInAsync();
                break;
            case AccountStep.Register:
                await Client.RegisterAsync(Email, Password);
                GoTo(AccountStep.Verify, keepPassword: true);
                break;
            case AccountStep.Verify:
                await Client.VerifyAsync(Email, Password, Code);
                await SignInAsync();
                break;
            case AccountStep.ForgotPassword:
                await Client.ForgotPasswordAsync(Email);
                GoTo(AccountStep.ResetPassword);
                break;
            case AccountStep.ResetPassword:
                await Client.ResetPasswordAsync(Email, Code, Password);
                await SignInAsync();
                break;
            case AccountStep.Delete:
                await Client.DeleteAccountAsync(Password);
                _status = null;
                Email = string.Empty;
                GoTo(AccountStep.SignIn);
                Info = "Your account is deleted.";
                break;
        }
    }

    private async Task SignInAsync(Guid? replaceDevice = null)
    {
        try
        {
            _status = await Client.SignInAsync(Email, Password, replaceDevice);
            GoTo(AccountStep.SignedIn);
        }
        catch (AccountException ex) when (ex.Code == AccountException.EmailNotVerified)
        {
            await Client.ResendCodeAsync(Email);
            GoTo(AccountStep.Verify, keepPassword: true);
        }
        catch (AccountException ex) when (ex.Code == AccountException.DeviceLimit)
        {
            Devices = ex.Devices;
            GoTo(AccountStep.ChooseDevice, keepPassword: true);
        }
    }

    private void GoTo(AccountStep step, bool keepPassword = false)
    {
        Error = null;
        Info = null;
        Code = string.Empty;
        if (!keepPassword)
        {
            Password = string.Empty;
            PasswordCleared?.Invoke(this, EventArgs.Empty);
        }

        Step = step;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        foreach (var name in new[] { nameof(IsSignedIn), nameof(CanStartLocks), nameof(HasSubscription), nameof(CanSubscribe), nameof(Summary), nameof(StatusText), nameof(Explanation) })
        {
            OnPropertyChanged(name);
        }
    }

    private async Task KeepUpdatedAsync()
    {
        while (!_closing.IsCancellationRequested)
        {
            await UpdateAsync();
            await PauseAsync(UpdateInterval);
        }
    }

    /// <summary>
    /// The payment happens in the browser, so this looks for the result for a while.
    /// </summary>
    private async Task WaitForPaymentAsync()
    {
        if (_isWaitingForPayment)
        {
            return;
        }

        _isWaitingForPayment = true;
        Info = "Finish the payment in your browser. This page updates by itself.";
        for (var i = 0; i < PaymentPolls && IsSignedIn && !HasSubscription && !_closing.IsCancellationRequested; i++)
        {
            await PauseAsync(PaymentPollInterval);
            await UpdateAsync();
        }

        _isWaitingForPayment = false;
        if (Step == AccountStep.SignedIn)
        {
            Info = HasSubscription ? "Thank you! Your subscription is active." : null;
        }
    }

    private async Task PauseAsync(TimeSpan time)
    {
        try
        {
            await Task.Delay(time, _closing.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task UpdateAsync()
    {
        if (!IsSignedIn || _closing.IsCancellationRequested)
        {
            return;
        }

        try
        {
            _status = await Client.UpdateAsync();
        }
        catch (Exception ex) when (ex is AccountException or IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // Offline is fine, because the last permission is valid for up to 72 hours.
            if (!IsSignedIn && Step is (AccountStep.SignedIn or AccountStep.Delete))
            {
                GoTo(AccountStep.SignIn);
                Info = "This computer was signed out. Sign in again to start new locks.";
            }
        }

        RefreshStatus();
    }

    private AsyncRelayCommand Busy(Func<object?, Task> action) => new(async parameter =>
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        Error = null;
        Info = null;
        try
        {
            await action(parameter);
        }
        catch (AccountException ex)
        {
            if (!IsSignedIn && Step is (AccountStep.SignedIn or AccountStep.Delete))
            {
                GoTo(AccountStep.SignIn);
            }

            Error = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Error = $"That did not work: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    });
}
