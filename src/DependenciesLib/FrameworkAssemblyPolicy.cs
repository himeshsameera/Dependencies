namespace Dependencies;

// CLR 4 can bind a contract such as System.Net.Http 4.2 to the runtime's 4.0 implementation.
// Only Framework assemblies participate, even when other tools live in the same directory.
internal static class FrameworkAssemblyPolicy
{
    private static readonly Dictionary<string, (string Token, int Major, int Minor)> Contracts =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool CanUnify(AssemblyIdentity reference, AssemblyIdentity implementation) =>
        implementation != null && reference.Culture.Length == 0 && implementation.Culture.Length == 0 &&
        string.Equals(reference.Name, implementation.Name, StringComparison.OrdinalIgnoreCase) &&
        Contracts.TryGetValue(reference.Name, out var contract) &&
        reference.PublicKeyToken == contract.Token && implementation.PublicKeyToken == contract.Token &&
        implementation.Version is { Minor: 0, Build: 0, Revision: 0 } && implementation.Version.Major == contract.Major &&
        (reference.Version.Major, reference.Version.Minor).CompareTo((contract.Major, contract.Minor)) <= 0;

    static FrameworkAssemblyPolicy()
    {
        // Grouped by public key token and highest unified major/minor, as reported by
        // .NET Framework 4.8.1 AppDomain.ApplyPolicy for the CLR and WPF directories.
        // Checking the table avoids loading the desktop CLR into the analyzer.
        static void Add(string token, int major, int minor, params string[] names)
        {
            foreach (var name in names)
                Contracts.Add(name, (token, major, minor));
        }

        Add("b03f5f7f11d50a3a", 2, 0, "Microsoft.VisualC.STLCLR");

        Add("cc7b13ffcd2ddd51", 2, 0, "netstandard");

        Add("31bf3856ad364e35", 4, 0,
            "Microsoft.Activities.Build", "Microsoft.Windows.ApplicationServer.Applications",
            "Microsoft.Workflow.Compiler", "PresentationBuildTasks", "PresentationCore", "PresentationFramework",
            "PresentationFramework.Aero", "PresentationFramework.Aero2", "PresentationFramework.AeroLite",
            "PresentationFramework.Classic", "PresentationFramework.Luna", "PresentationFramework.Royale",
            "PresentationUI", "ReachFramework", "System.Activities", "System.Activities.Core.Presentation",
            "System.Activities.DurableInstancing", "System.Activities.Presentation",
            "System.ComponentModel.DataAnnotations", "System.Printing", "System.Runtime.DurableInstancing",
            "System.ServiceModel.Activation", "System.ServiceModel.Activities", "System.ServiceModel.Channels",
            "System.ServiceModel.Discovery", "System.ServiceModel.Internals", "System.ServiceModel.Routing",
            "System.ServiceModel.Web", "System.Speech", "System.Web.Abstractions", "System.Web.ApplicationServices",
            "System.Web.DataVisualization", "System.Web.DataVisualization.Design", "System.Web.DynamicData",
            "System.Web.DynamicData.Design", "System.Web.Extensions", "System.Web.Extensions.Design",
            "System.Web.Routing", "System.Windows.Forms.DataVisualization",
            "System.Windows.Forms.DataVisualization.Design", "System.Workflow.Activities",
            "System.Workflow.ComponentModel", "System.Workflow.Runtime", "System.WorkflowServices",
            "System.Xaml.Hosting", "UIAutomationClient", "UIAutomationClientsideProviders", "UIAutomationProvider",
            "UIAutomationTypes", "WindowsBase", "WindowsFormsIntegration", "XamlBuildTask", "XsdBuildTask");

        Add("b03f5f7f11d50a3a", 4, 0,
            "Accessibility", "CustomMarshalers", "ISymWrapper", "Microsoft.Build", "Microsoft.Build.Conversion.v4.0",
            "Microsoft.Build.Engine", "Microsoft.Build.Framework", "Microsoft.Build.Tasks.v4.0",
            "Microsoft.Build.Utilities.v4.0", "Microsoft.CSharp", "Microsoft.Transactions.Bridge",
            "Microsoft.Transactions.Bridge.Dtc", "Microsoft.Win32.Primitives", "System.AddIn.Contract",
            "System.Collections", "System.Collections.Concurrent", "System.Collections.NonGeneric",
            "System.Collections.Specialized", "System.ComponentModel", "System.ComponentModel.Annotations",
            "System.ComponentModel.EventBasedAsync", "System.Configuration", "System.Configuration.Install",
            "System.Console", "System.Deployment", "System.Design", "System.Diagnostics.Contracts",
            "System.Diagnostics.Debug", "System.Diagnostics.FileVersionInfo",
            "System.Diagnostics.TextWriterTraceListener", "System.Diagnostics.Tools", "System.Diagnostics.TraceSource",
            "System.DirectoryServices", "System.DirectoryServices.Protocols", "System.Drawing", "System.Drawing.Design",
            "System.Drawing.Primitives", "System.Dynamic", "System.Dynamic.Runtime", "System.EnterpriseServices",
            "System.Globalization", "System.Globalization.Calendars", "System.IO.FileSystem",
            "System.IO.FileSystem.DriveInfo", "System.IO.FileSystem.Primitives", "System.IO.FileSystem.Watcher",
            "System.IO.IsolatedStorage", "System.IO.Log", "System.IO.MemoryMappedFiles", "System.IO.Pipes",
            "System.IO.UnmanagedMemoryStream", "System.Linq.Parallel", "System.Linq.Queryable", "System.Management",
            "System.Messaging", "System.Net", "System.Net.Http.Rtc", "System.Net.Http.WebRequest",
            "System.Net.NameResolution", "System.Net.Ping", "System.Net.Primitives", "System.Net.Requests",
            "System.Net.Security", "System.Net.WebHeaderCollection", "System.Net.WebSockets",
            "System.Net.WebSockets.Client", "System.Numerics.Vectors", "System.ObjectModel", "System.Reflection.Emit",
            "System.Reflection.Emit.ILGeneration", "System.Reflection.Emit.Lightweight", "System.Reflection.Extensions",
            "System.Reflection.Primitives", "System.Resources.Reader", "System.Resources.ResourceManager",
            "System.Resources.Writer", "System.Runtime.Caching", "System.Runtime.CompilerServices.VisualC",
            "System.Runtime.Handles", "System.Runtime.InteropServices.RuntimeInformation",
            "System.Runtime.InteropServices.WindowsRuntime", "System.Runtime.Numerics",
            "System.Runtime.Serialization.Formatters", "System.Runtime.Serialization.Formatters.Soap",
            "System.Runtime.Serialization.Json", "System.Security", "System.Security.Claims",
            "System.Security.Cryptography.Csp", "System.Security.Cryptography.Encoding",
            "System.Security.Cryptography.Primitives", "System.Security.Principal", "System.ServiceModel.Duplex",
            "System.ServiceModel.Http", "System.ServiceModel.NetTcp", "System.ServiceModel.Primitives",
            "System.ServiceModel.Security", "System.ServiceProcess", "System.Text.Encoding",
            "System.Text.Encoding.Extensions", "System.Threading", "System.Threading.Tasks",
            "System.Threading.Tasks.Parallel", "System.Threading.Thread", "System.Threading.ThreadPool",
            "System.Threading.Timer", "System.Web", "System.Web.Mobile", "System.Web.RegularExpressions",
            "System.Web.Services", "System.Windows", "System.Xml.XDocument", "System.Xml.XPath",
            "System.Xml.XmlDocument", "System.Xml.XmlSerializer", "sysglobl");

        Add("b77a5c561934e089", 4, 0,
            "Microsoft.Internal.Tasks.Dataflow", "PresentationFramework-SystemCore", "PresentationFramework-SystemData",
            "PresentationFramework-SystemDrawing", "PresentationFramework-SystemXml",
            "PresentationFramework-SystemXmlLinq", "SMDiagnostics", "System", "System.AddIn",
            "System.ComponentModel.Composition", "System.ComponentModel.Composition.Registration", "System.Core",
            "System.Data", "System.Data.DataSetExtensions", "System.Data.Entity", "System.Data.Entity.Design",
            "System.Data.Linq", "System.Data.OracleClient", "System.Data.Services", "System.Data.Services.Client",
            "System.Data.Services.Design", "System.Data.SqlXml", "System.Device",
            "System.DirectoryServices.AccountManagement", "System.IO.Compression.FileSystem",
            "System.IO.Compression.ZipFile", "System.IdentityModel", "System.IdentityModel.Selectors",
            "System.IdentityModel.Services", "System.Management.Instrumentation", "System.Numerics",
            "System.Reflection.Context", "System.Runtime.Remoting", "System.Runtime.Serialization",
            "System.Runtime.WindowsRuntime", "System.Runtime.WindowsRuntime.UI.Xaml", "System.ServiceModel",
            "System.ServiceModel.ServiceMoniker40", "System.ServiceModel.WasHosting", "System.Transactions",
            "System.Web.Entity", "System.Web.Entity.Design", "System.Windows.Controls.Ribbon", "System.Windows.Forms",
            "System.Windows.Input.Manipulations", "System.Windows.Presentation", "System.Xaml", "System.Xml",
            "System.Xml.Linq", "System.Xml.Serialization", "mscorlib");

        Add("cc7b13ffcd2ddd51", 4, 0, "System.ValueTuple");

        Add("b03f5f7f11d50a3a", 4, 1,
            "System.AppContext", "System.ComponentModel.Primitives", "System.ComponentModel.TypeConverter",
            "System.Diagnostics.Process", "System.Diagnostics.StackTrace", "System.Globalization.Extensions",
            "System.IO", "System.Linq", "System.Linq.Expressions", "System.Net.NetworkInformation", "System.Reflection",
            "System.Runtime", "System.Runtime.Extensions", "System.Runtime.InteropServices",
            "System.Runtime.Serialization.Xml", "System.Security.Cryptography.X509Certificates",
            "System.Security.SecureString", "System.Text.RegularExpressions", "System.Threading.Overlapped",
            "System.Xml.ReaderWriter", "System.Xml.XPath.XDocument");

        Add("b03f5f7f11d50a3a", 4, 2,
            "System.Data.Common", "System.Diagnostics.Tracing", "System.Net.Http", "System.Net.Sockets",
            "System.Runtime.Serialization.Primitives");

        Add("b77a5c561934e089", 4, 2, "System.IO.Compression");

        Add("b03f5f7f11d50a3a", 4, 3, "System.Security.Cryptography.Algorithms");

        Add("b03f5f7f11d50a3a", 10, 0,
            "Microsoft.JScript", "Microsoft.VisualBasic", "Microsoft.VisualBasic.Activities.Compiler",
            "Microsoft.VisualBasic.Compatibility", "Microsoft.VisualBasic.Compatibility.Data", "Microsoft.VisualC");
    }
}
