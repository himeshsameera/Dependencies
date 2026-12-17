namespace Dependencies;

public sealed class CustomHeaderViewModel(string header)
{
    public string Header { get; } = header;
}
