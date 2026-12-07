using System;
using System.Collections.Generic;
using System.Text;
using UI.Common;
using Vision.Graph;
using UI.Calibration;
using UI.Fov;
using UI.Main;

namespace UI.Graph
{
    public class ConnectionViewModel: ViewModelBase
    {
        public Connection Model { get; }
        public ConnectorViewModel Source { get; }
        public ConnectorViewModel Target { get; }

        public ConnectionViewModel(Connection model, ConnectorViewModel source, ConnectorViewModel target)
        {
            Model = model;
            Source = source;
            Target = target;
        }

        public ConnectionViewModel()
        {
        }

    }
}
