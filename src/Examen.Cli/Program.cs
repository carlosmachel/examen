using Examen.Cli;

var app = new ExamenCliApp();
return await app.RunAsync(args, Console.Out, Console.Error, Console.In);
