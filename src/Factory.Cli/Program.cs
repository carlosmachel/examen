using Factory.Cli;

var app = new FactoryCliApp();
return await app.RunAsync(args, Console.Out, Console.Error, Console.In);
