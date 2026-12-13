using DocShelf.Server;

var app = ServerApp.Build(args);
app.Run();

// WebApplicationFactory and the tests need a public entry type.
public partial class Program;
