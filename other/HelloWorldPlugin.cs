using System;
using Microsoft.Xrm.Sdk;

namespace PluginFiltrageDataverse
{
    /// <summary>
    /// Plug-in Hello World lié à la Custom API "test1_HelloWorld".
    /// Entrée  : InputText  (String)
    /// Sortie  : OutputText (String)
    /// </summary>
    public class HelloWorldPlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            // Service de logs (visible dans le Plugin Trace Log de Dataverse)
            var tracingService = (ITracingService)serviceProvider.GetService(typeof(ITracingService));

            // Contexte d'exécution (contient les paramètres d'entrée/sortie et l'utilisateur courant)
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));

            // Service Dataverse exécuté avec les droits de l'utilisateur appelant (sécurité)
            var serviceFactory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = serviceFactory.CreateOrganizationService(context.UserId);

            try
            {
                tracingService.Trace("Début de HelloWorldPlugin.");

                // Lecture du paramètre d'entrée "InputText"
                string inputText = context.InputParameters.Contains("InputText")
                    ? context.InputParameters["InputText"] as string
                    : string.Empty;

                tracingService.Trace($"InputText reçu : {inputText}");

                // Construction de la réponse
                string outputText = $"Bonjour depuis Dataverse ! Reçu : \"{inputText}\" (UserId: {context.UserId})";

                // Écriture du paramètre de sortie "OutputText"
                context.OutputParameters["OutputText"] = outputText;

                tracingService.Trace("Fin de HelloWorldPlugin.");
            }
            catch (Exception ex)
            {
                tracingService.Trace($"Erreur dans HelloWorldPlugin : {ex}");
                throw new InvalidPluginExecutionException($"Erreur dans HelloWorldPlugin : {ex.Message}", ex);
            }
        }
    }
}
