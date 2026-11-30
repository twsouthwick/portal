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
