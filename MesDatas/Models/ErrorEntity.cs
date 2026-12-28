using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MesDatas.Utility;
using MesDatas.MyEnum;

namespace MesDatas.Models
{
    class ErrorEntity
    {
        public PlcCode PlcCode { get; set; } = PlcCode.PLC1;

        public string FeedBackAddress { get; set; }

        public short? FeedbackValue { get; set; }

        public bool IsBlockingError { get; set; }

        /// <summary>
        /// 强制阻塞报警：即使全局切换为非阻塞模式，也必须通过“报警清除”手动确认后才能通知 PLC。
        /// </summary>
        public bool ForceBlocking { get; set; }

        /// <summary>
        /// 是否同步在首页运行状态框（lblRunningStatus）以红色字体高亮提示该报警。
        /// </summary>
        public bool ShowInRunningStatus { get; set; }

        /// <summary>
        /// 报警被清除（并完成 PLC 反馈写入）后的通知回调，用于唤醒等待的后台线程。
        /// </summary>
        public Action OnCleared { get; set; }

        public string UserMessage { get; set; }

        public string LogMessage { get; set; }

        public bool WriteToErrorLog { get; set; } = true;

        internal RouteCheckTraceContext RouteCheckTrace { get; set; }

        internal ProductPassTraceContext ProductPassTrace { get; set; }

        public DateTime timeStamp;
    }
}
