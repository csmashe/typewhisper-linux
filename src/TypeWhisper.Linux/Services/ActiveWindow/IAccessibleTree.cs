namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>The accessibility reads <see cref="AtSpiFocusedFieldProbe" /> needs. None of them returns field text.</summary>
internal interface IAccessibleTree : IDisposable
{
    Task<List<AtSpiElementRef>> GetAppsAsync(CancellationToken ct);
    Task<int> GetProcessIdAsync(string busName, CancellationToken ct);
    Task<string> GetWindowTitleAsync(AtSpiElementRef window, CancellationToken ct);

    /// <summary>Makes Chromium and Electron apps expose their page; no effect on other toolkits.</summary>
    Task UnlockAsync(AtSpiElementRef app, CancellationToken ct);

    Task<List<AtSpiElementRef>> GetChildrenAsync(AtSpiElementRef element, CancellationToken ct);

    /// <summary>The first word of the element's AtspiStateType bits.</summary>
    Task<uint> GetStatesAsync(AtSpiElementRef element, CancellationToken ct);

    Task<uint> GetRoleAsync(AtSpiElementRef element, CancellationToken ct);

    /// <summary>The focused elements below a window in one call; throws where the toolkit can't search.</summary>
    Task<List<AtSpiElementRef>> FindFocusedAsync(AtSpiElementRef window, CancellationToken ct);
}
