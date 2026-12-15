using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Common;

namespace Schemata.Authorization.Foundation.Handlers;

public sealed class SessionManagementHandler(
    ICheckSessionOriginStore           origins,
    IOptions<SessionManagementOptions> options,
    IHttpContextAccessor               accessor
) : SessionManagementEndpoint
{
    public override async Task<string> CheckSessionAsync(CancellationToken ct) {
        var digests = await origins.GetOriginDigestsAsync(ct);
        var http = accessor.HttpContext ?? throw new InvalidOperationException("The check-session endpoint requires an executing request.");
        return BuildHtml(
            JsonSerializer.Serialize(digests),
            http.RequestServices.GetRequiredService<BrowserCookieNames>().Get(options.Value.OpStateCookieName));
    }

    private static string BuildHtml(string digests, string cookieName) {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html><head><title>OP Check Session</title></head><body><script>");
        html.Append("(function(){'use strict';");
        html.Append("const ORIGINS=new Set(").Append(digests).Append(");");
        html.Append("const COOKIE_NAME=").Append(JsonSerializer.Serialize(cookieName)).Append(';');
        html.Append("function readCookie(n){const p=document.cookie.split('; ').find(v=>v.startsWith(n+'='));return p?decodeURIComponent(p.slice(n.length+1)):'';}");
        html.Append("function b64u(bytes){let s='';for(const b of bytes)s+=String.fromCharCode(b);return btoa(s).replace(/\\+/g,'-').replace(/\\//g,'_').replace(/=+$/,'');}");
        html.Append("function hex(bytes){let s='';for(const b of bytes)s+=b.toString(16).padStart(2,'0');return s;}");
        html.Append("async function sha256(s){return new Uint8Array(await crypto.subtle.digest('SHA-256',new TextEncoder().encode(s)));}");
        html.Append("function reply(e,v){if(e.source)e.source.postMessage(v,e.origin);}");
        html.Append("window.addEventListener('message',async function(e){");
        html.Append("if(typeof e.data!=='string'){reply(e,'error');return;}");
        html.Append("const p=e.data.split(' ');if(p.length!==2||!p[0]||!p[1]){reply(e,'error');return;}");
        html.Append("const key=hex(await sha256(p[0]+' '+e.origin));if(!ORIGINS.has(key)){reply(e,'error');return;}");
        html.Append("const state=p[1].split('.');if(state.length!==2||!state[0]||!state[1]){reply(e,'error');return;}");
        html.Append("const actual=b64u(await sha256(p[0]+' '+e.origin+' '+readCookie(COOKIE_NAME)+' '+state[1]));");
        html.Append("reply(e,actual===state[0]?'unchanged':'changed');");
        html.Append("});})();</script></body></html>");
        return html.ToString();
    }
}