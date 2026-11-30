{{/* ConfigMap and pod reads required by site dependency watches. */}}
{{- define "digital-fortress.dependencyRules" }}
{{- if .Values.rbac.configMaps }}
  - apiGroups: [""]
    resources: ["configmaps"]
    verbs: ["get", "list", "watch"]
{{- end }}
{{- if .Values.rbac.pods }}
  - apiGroups: [""]
    resources: ["pods"]
    verbs: ["list", "watch"]
{{- end }}
{{- end }}

{{- define "digital-fortress.dataProtectionSecretName" -}}
{{- if .Values.dataProtection.existingSecret -}}
{{- .Values.dataProtection.existingSecret -}}
{{- else if le (len .Release.Name) 47 -}}
{{- printf "%s-data-protection" .Release.Name -}}
{{- else -}}
{{- printf "%s-%s-data-protection" (.Release.Name | trunc 38 | trimSuffix "-") (.Release.Name | sha256sum | trunc 8) -}}
{{- end -}}
{{- end }}
