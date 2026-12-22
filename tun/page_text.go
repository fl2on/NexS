package main

import (
	"net/http"
	"strings"
)

type pageText func(string) string

func spanishPage(s string) string { return s }

func browserLanguage(req *http.Request) pageText {
	pref := strings.ToLower(strings.TrimSpace(req.Header.Get("Accept-Language")))
	first, _, _ := strings.Cut(pref, ",")
	tag, _, _ := strings.Cut(first, ";")
	if tag == "en" || strings.HasPrefix(tag, "en-") {
		return englishPage.Replace
	}
	return spanishPage
}

// Translate only static templates and built-in messages before inserting escaped user data.
var englishPage = strings.NewReplacer(
	"manda datos a un webhook de Discord", "sends data to a Discord webhook",
	"manda datos a un bot de Telegram", "sends data to a Telegram bot",
	"descarga y ejecuta código de internet", "downloads and runs code from the internet",
	"PowerShell con un comando escondido en base64", "runs a hidden PowerShell command encoded in Base64",
	"desactiva Windows Defender para una carpeta", "disables Windows Defender for a folder",
	"borra las copias de seguridad (ransomware)", "deletes backups (ransomware)",
	"ejecuta código escondido (Python)", "runs hidden Python code",
	"ejecuta código escondido (JavaScript)", "runs hidden JavaScript code",
	"lee los datos de sesión de Discord o del navegador (tokens)", "reads Discord or browser session tokens",
	"lee contraseñas o cookies del navegador", "reads browser passwords or cookies",
	"busca billeteras de criptomonedas", "looks for cryptocurrency wallets",
	"descarga con herramientas de Windows (técnica de malware)", "uses Windows tools to download files (possible malware)",
	"lang=\"es\"", "lang=\"en\"",
	"Bloqueado por NexS", "Blocked by NexS",
	"NexS bloqueó esta página", "NexS blocked this page",
	"Motivo:", "Reason:",
	"Está en una lista pública de sitios que se hacen pasar por bancos, tiendas o redes sociales para robar contraseñas, tarjetas o dinero.", "This site is listed as impersonating a bank, shop or social network to steal passwords or payment details.",
	"No escribas contraseñas ni datos de pago aquí.", "Do not enter passwords or payment details here.",
	"Si te llegó por mensaje o correo, bórralo.", "Delete any message or email that sent you here.",
	"Volver a un sitio seguro", "Go back",
	"Solo si confías en este sitio. ¿Permitirlo de todas formas?", "Only continue if you trust this site. Allow it anyway?",
	"Conozco este sitio, permitirlo", "I trust this site. Allow it",
	"Protección de NexS", "NexS protection",
	"queda permitido. Abriendo en unos segundos…", "is now allowed. Opening in a few seconds…",
	"phishing o estafa", "phishing or scam",
	"anuncios o rastreo", "ad or tracker",
	"dominio con letras falsas (homógrafo)", "lookalike domain",
	"peligroso según VirusTotal", "flagged by VirusTotal",
	"IP logger: quería tu IP", "IP logger detected",
	"código sospechoso", "suspicious code",
	"Este código hace cosas raras", "Suspicious code detected",
	"NexS lo leyó antes de mostrártelo, sin ejecutarlo, y encontró que:", "NexS checked this code without running it and found the following:",
	"No lo copies ni lo ejecutes si no sabes exactamente qué hace.", "Only copy or run this code if you know exactly what it does.",
	"Volver atrás", "Go back",
	"Ver el código igualmente", "View code anyway",
	"Sin peligro conocido", "No known threats",
	"Este enlace lleva a", "This link leads to",
	"Peligroso ·", "Danger ·",
	"Cuidado:", "Warning:",
	"saltos", "redirects",
	"salto", "redirect",
	"Ir a %s", "Go to %s",
	"Te quedas aquí", "Redirect canceled",
	"Quedarme aquí", "Stay here",
	"NexS revisó este acortador", "NexS checked this link",
	"Sin rastreadores (utm, fbclid…) y en https. NexS lo abrió sin ejecutar nada de la página.", "Tracking parameters removed. NexS checked this HTTPS link without running page scripts.",
	"Seguir por %s", "Continue via %s",
)
