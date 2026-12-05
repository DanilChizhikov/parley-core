namespace Parley.Core
{
    public enum PermissionMode : byte
    {
        Manual = 0,
        AcceptEdits = 1,
        Plan = 2,
        FullAuto = 3,
        Auto = 4,
        BypassPermissions = 5,
        DontAsk = 6,
    }
}
