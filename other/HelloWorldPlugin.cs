using System;
using Microsoft.Xrm.Sdk;

namespace PluginFiltrageDataverse
{
    /// <summary>
    /// Plug-in POC initial lié à la Custom API "test1_HelloWorld" (conservé pour compatibilité du package Dataverse).
    /// </summary>
    public class HelloWorldPlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            string input = context.InputParameters.Contains("InputText") ? context.InputParameters["InputText"] as string : "";
            context.OutputParameters["OutputText"] = $"Bonjour depuis Dataverse ! Reçu : \"{input}\" (UserId: {context.UserId})";
        }
    }
}
