namespace MQVirtualDesktop;

/// <summary>客户端声明、执行端和接管界面共同遵守的上限。</summary>
static class ToolLimits
{
    public const int WindowPageSize = 256;
    public const int Elements = 500;
    public const int Labels = 60;
    public const int Depth = 20;
    public const int TypeCharacters = 2048;
    public const int DragPoints = 32;
    public const int CharacterDelayMs = 500;
    public const int FolderCharacters = 2048;
    public const int ScrollSteps = 24;
    public const int BatchSteps = 8, StepText = 500;
}
