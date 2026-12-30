namespace Schemata.Identity.Skeleton;

/// <summary>Constants used by the Identity domain.</summary>
public static class SchemataIdentityConstants
{
    public static class Contracts
    {
        public const string Login                  = "identity.v1.login";
        public const string LoginCleanup           = "identity.login_cleanup";
        public const string Refresh                = "identity.v1.refresh";
        public const string GetProfile             = "identity.v1.get-profile";
        public const string Register               = "identity.v1.register";
        public const string Confirm                = "identity.v1.confirm";
        public const string SendConfirmation       = "identity.v1.send-confirmation";
        public const string ForgotPassword         = "identity.v1.forgot-password";
        public const string ResetPassword          = "identity.v1.reset-password";
        public const string ChangeEmail            = "identity.v1.change-email";
        public const string ChangePhone            = "identity.v1.change-phone";
        public const string ChangePassword         = "identity.v1.change-password";
        public const string GetAuthenticator       = "identity.v1.get-authenticator";
        public const string EnrollAuthenticator    = "identity.v1.enroll-authenticator";
        public const string DowngradeAuthenticator = "identity.v1.downgrade-authenticator";
    }
}
