using TasksBar.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wpf.Ui;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Wpf.Ui.Controls;
using System.Linq;

namespace TasksBar.Services
{
    /// <summary>
    /// Managed host of the application.
    /// </summary>
    public class ApplicationHostService : IHostedService
    {
        private readonly IServiceProvider _serviceProvider;

        private INavigationWindow _navigationWindow;

        // Add this line right here:
        private StreamDeckServer _sdServer;

        public ApplicationHostService(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        /// <summary>
        /// Triggered when the application host is ready to start the service.
        /// </summary>
        /// <param name="cancellationToken">Indicates that the start process has been aborted.</param>
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _sdServer = new StreamDeckServer();

            // Creates the flyout, which loads the settings, so this must come before reading them
            await HandleActivationAsync();

            // Only start the server on boot if the user has it enabled
            if (AppConfig.Settings.EnableStreamDeck)
            {
                _sdServer.Start();
            }
        }
        /// <summary>
        /// Triggered when the application host is performing a graceful shutdown.
        /// </summary>
        /// <param name="cancellationToken">Indicates that the shutdown process should no longer be graceful.</param>
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _sdServer?.Stop();
            await Task.CompletedTask;

        }

        /// <summary>
        /// Creates main window during activation.
        /// </summary>
        private async Task HandleActivationAsync()
        {
            if (!App.Current.Windows.OfType<TasksFlyoutWindow>().Any())
            {
                var mainWindow = _serviceProvider.GetService(typeof(TasksFlyoutWindow)) as TasksFlyoutWindow;
                mainWindow?.Show();
            }

            await Task.CompletedTask;
        }
    }
}
