using Altlas.LlmSimulator;

var app = SimulatorApp.Create(args);
app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine(SimulatorApp.Banner(app.Urls)));
app.Run();
