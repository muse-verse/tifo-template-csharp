// SPDX-License-Identifier: MIT-0
using Service;

ServiceConfig config;
try
{
    config = ServiceConfig.LoadFromEnvironment();
}
catch (ConfigException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

await using var app = ServiceApp.Build(config);
await app.RunAsync().ConfigureAwait(false);
return 0;
