# 安全策略

[English](SECURITY.md)

## 支持的版本

| 版本 | 是否支持 |
|---|---|
| 1.3.x | 是 |
| < 1.3 | 否 |

## 报告漏洞

请**不要**通过公开的 GitHub Issue 报告安全漏洞。

请改用 [GitHub Security Advisories](https://github.com/masastack/MASA.Lingua/security/advisories/new) 私密报告（「Report a vulnerability」）。请尽量包含：

- 问题类型（如注入、鉴权绕过、信息泄露）
- 影响的组件（服务端分发端点、管理后台、SDK、CLI）
- 逐步复现步骤或 PoC
- 影响评估

我们的目标是 5 个工作日内确认收到报告，并向你同步修复进展。

## 安全模型说明

平台文档化的访问模型（读端点匿名、写端点独立控制、管理后台仅 SSO 登录——见 [docs/deployment.zh-CN.md](docs/deployment.zh-CN.md#访问模型)）是面向受控网段的设计决策，不属于漏洞；对它们的意见请先走常规 Issue。
