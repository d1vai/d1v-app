namespace D1V.Workbench.Cloud;

/// <summary>Where a load stands. A failed refresh keeps what was loaded and stays <see cref="Loaded"/>.</summary>
public enum CloudLoad { Idle, Loading, Loaded, Failed }
