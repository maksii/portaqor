// Alerts of the reference deployment. app.bicep uses this file.
param location string
param name string
param email string
param appId string
param databaseId string
param insightsId string

resource group 'Microsoft.Insights/actionGroups@2023-01-01' = {
  name: '${name}-alerts'
  location: 'global'
  properties: {
    groupShortName: take(name, 12)
    enabled: true
    emailReceivers: empty(email) ? [] : [{ name: 'operator', emailAddress: email, useCommonAlertSchema: true }]
  }
}

var metricAlerts = [
  { key: 'server-errors', scope: appId, metric: 'Requests', operator: 'GreaterThan', threshold: 10, aggregation: 'Total', window: 'PT5M', severity: 2, status: '5xx', text: 'More than 10 answers with a server error in 5 minutes.' }
  { key: 'no-instance', scope: appId, metric: 'Replicas', operator: 'LessThan', threshold: 1, aggregation: 'Maximum', window: 'PT5M', severity: 1, status: '', text: 'No instance runs.' }
  { key: 'restarts', scope: appId, metric: 'RestartCount', operator: 'GreaterThan', threshold: 3, aggregation: 'Maximum', window: 'PT15M', severity: 2, status: '', text: 'An instance restarted more than 3 times.' }
  { key: 'database-down', scope: databaseId, metric: 'is_db_alive', operator: 'LessThan', threshold: 1, aggregation: 'Maximum', window: 'PT5M', severity: 1, status: '', text: 'PostgreSQL does not answer.' }
  { key: 'database-storage', scope: databaseId, metric: 'storage_percent', operator: 'GreaterThan', threshold: 80, aggregation: 'Average', window: 'PT15M', severity: 2, status: '', text: 'PostgreSQL uses more than 80 percent of its storage.' }
  { key: 'database-cpu', scope: databaseId, metric: 'cpu_percent', operator: 'GreaterThan', threshold: 80, aggregation: 'Average', window: 'PT15M', severity: 3, status: '', text: 'PostgreSQL uses more than 80 percent of its CPU.' }
]

resource metrics 'Microsoft.Insights/metricAlerts@2018-03-01' = [for alert in metricAlerts: {
  name: '${name}-${alert.key}'
  location: 'global'
  properties: {
    description: alert.text
    severity: alert.severity
    enabled: true
    scopes: [alert.scope]
    evaluationFrequency: 'PT1M'
    windowSize: alert.window
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: alert.key
          metricName: alert.metric
          operator: alert.operator
          threshold: alert.threshold
          timeAggregation: alert.aggregation
          dimensions: empty(alert.status) ? [] : [{ name: 'statusCodeCategory', operator: 'Include', values: [alert.status] }]
        }
      ]
    }
    actions: [{ actionGroupId: group.id }]
  }
}]

// Errors that the service writes to its log, such as a job that is given up or a dependency that stays unreachable.
resource errors 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = {
  name: '${name}-errors'
  location: location
  properties: {
    description: 'More than 20 errors in the log in 15 minutes.'
    severity: 2
    enabled: true
    scopes: [insightsId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      allOf: [
        {
          query: 'traces | where severityLevel >= 3'
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 20
        }
      ]
    }
    actions: { actionGroups: [group.id] }
  }
}
