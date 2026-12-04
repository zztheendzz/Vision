using System;
using System.Collections.Generic;
using System.Text;

namespace Communication.Common.Config
{
    enum ConnectionKind
    {
        TcpClient,
        TcpServer, 
        Serial,
        MQTT
    }
}