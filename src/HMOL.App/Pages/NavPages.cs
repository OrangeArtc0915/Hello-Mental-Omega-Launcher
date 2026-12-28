namespace HMOL.App.Pages;

/// <summary>侧栏导航对应的页面编号。</summary>
public static class NavPages
{
    public const int Home = 0;

    /// <summary>游戏实例快捷入口：直达实例列表。</summary>
    public const int Instances = 1;

    /// <summary>实例管理分组页：子侧栏包含实例列表、包管理、存档管理、备份管理、工具与清理。</summary>
    public const int InstanceManager = 2;

    public const int Multiplayer = 3;

    /// <summary>下载页：运行库（组网组件 / 7-Zip）与启动器补丁的下载入口。</summary>
    public const int Download = 4;

    public const int Log = 5;

    public const int Settings = 6;
}
